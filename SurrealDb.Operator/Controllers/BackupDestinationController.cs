using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using k8s;
using k8s.Autorest;
using k8s.Models;
using KubeOps.Abstractions.Rbac;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Controllers;

[EntityRbac(typeof(BackupDestination), Verbs = RbacVerb.All)]
[EntityRbac(typeof(V1Secret), Verbs = RbacVerb.Get | RbacVerb.Create | RbacVerb.Update | RbacVerb.Patch)]
[EntityRbac(typeof(BackupStorageLocation), Verbs = RbacVerb.All)]
public class BackupDestinationController(
  IKubernetesClient client,
  IKubernetes kubernetes,
  ILogger<BackupDestinationController> logger
) : IEntityController<BackupDestination>
{
  private ICustomObjectsOperations customObjects => kubernetes.CustomObjects;

  private const string VeleroNamespace = "velero";
  private const string FinalizerName = "surrealdb.io/destination-finalizer";

  // Requeue intervals
  private static readonly TimeSpan RequeueWhileUnavailable = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan RequeueWhenAvailable = TimeSpan.FromMinutes(5);

  // JSON options for status serialization: camelCase keys + skip nulls.
  private static readonly JsonSerializerOptions StatusJsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public async Task<ReconciliationResult<BackupDestination>> ReconcileAsync(
    BackupDestination entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    var name = entity.Metadata.Name;
    logger.LogInformation("Reconciling BackupDestination {Namespace}/{Name}", ns, name);

    // Ensure finalizer is present for cross-namespace cleanup.
    if (entity.Metadata.Finalizers == null || !entity.Metadata.Finalizers.Contains(FinalizerName))
    {
      entity.Metadata.Finalizers ??= [];
      entity.Metadata.Finalizers.Add(FinalizerName);
      await client.UpdateAsync(entity, ct);
    }

    // ── 1. Validate spec fields ────────────────────────────────────────────
    if (string.IsNullOrEmpty(entity.Spec.Bucket))
      return await MarkNotReadyAsync(entity, ns, "ValidationFailed", "spec.bucket is required", ct);

    if (string.IsNullOrEmpty(entity.Spec.CredentialSecretRef.Name))
      return await MarkNotReadyAsync(entity, ns, "ValidationFailed", "spec.credentialSecretRef.name is required", ct);

    // ── 2. Resolve credential Secret in caller's namespace ─────────────────
    var credSecret = await client.GetAsync<V1Secret>(entity.Spec.CredentialSecretRef.Name, ns, ct);
    if (credSecret == null)
      return await MarkNotReadyAsync(entity, ns, "CredentialSecretNotFound",
        $"Secret '{entity.Spec.CredentialSecretRef.Name}' not found in namespace '{ns}'", ct);

    var credKey = entity.Spec.CredentialSecretRef.Key;
    if (string.IsNullOrEmpty(credKey))
      return await MarkNotReadyAsync(entity, ns, "ValidationFailed", "spec.credentialSecretRef.key is required", ct);

    if (credSecret.Data == null || !credSecret.Data.ContainsKey(credKey))
      return await MarkNotReadyAsync(entity, ns, "CredentialKeyNotFound",
        $"Key '{credKey}' not found in Secret '{entity.Spec.CredentialSecretRef.Name}'", ct);

    // ── 3. Mirror Secret into velero namespace ─────────────────────────────
    var mirroredSecretName = GetMirroredSecretName(ns, name);
    await EnsureMirroredSecretAsync(credSecret, credKey, mirroredSecretName, ns, name, ct);

    // ── 4. Build and apply BackupStorageLocation ───────────────────────────
    var bslName = GetBslName(ns, name);
    await EnsureBslAsync(entity, bslName, mirroredSecretName, credKey, ns, name, ct);

    // ── 5. Read back BSL status ────────────────────────────────────────────
    var bslPhase = await GetBslPhaseAsync(bslName, ct);

    // ── 6. Update our status ───────────────────────────────────────────────
    entity.Status.BslName = bslName;
    entity.Status.Phase = bslPhase;
    entity.Status.Ready = bslPhase == BackupStorageLocation.Phases.Available;
    entity.Status.LastValidated = DateTime.UtcNow.ToString("O");

    SetCondition(entity, "Ready",
      entity.Status.Ready ? "True" : "False",
      entity.Status.Ready ? "BslAvailable" : "BslUnavailable",
      entity.Status.Ready
        ? $"Velero BackupStorageLocation '{bslName}' is Available"
        : $"Velero BackupStorageLocation '{bslName}' phase: {bslPhase ?? "unknown"}");

    await CommitStatusAsync(entity, ct);

    // ── 7. Requeue strategy ────────────────────────────────────────────────
    return ReconciliationResult<BackupDestination>.Success(entity,
      entity.Status.Ready ? RequeueWhenAvailable : RequeueWhileUnavailable);
  }

  public async Task<ReconciliationResult<BackupDestination>> DeletedAsync(
    BackupDestination entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    var name = entity.Metadata.Name;
    logger.LogInformation("BackupDestination {Namespace}/{Name} deleted — cleaning up Velero resources", ns, name);

    var bslName = GetBslName(ns, name);
    var mirroredSecretName = GetMirroredSecretName(ns, name);

    await DeleteVeleroResourceAsync(bslName, mirroredSecretName, ct);

    return ReconciliationResult<BackupDestination>.Success(entity);
  }

  // ─── BSL provisioning ─────────────────────────────────────────────────────

  private async Task EnsureMirroredSecretAsync(
    V1Secret source, string credKey, string mirroredName, string sourceNs, string destName, CancellationToken ct)
  {
    var existing = await GetSecretInVeleroAsync(mirroredName, ct);
    var desiredData = new Dictionary<string, byte[]>
    {
      [credKey] = source.Data![credKey],
    };

    var labels = new Dictionary<string, string>
    {
      [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
      ["surrealdb.io/destination-namespace"] = sourceNs,
      ["surrealdb.io/destination-name"] = destName,
    };

    if (existing == null)
    {
      var secret = new V1Secret
      {
        Metadata = new V1ObjectMeta
        {
          Name = mirroredName,
          NamespaceProperty = VeleroNamespace,
          Labels = labels,
        },
        Data = desiredData,
      };

      try
      {
        await client.CreateAsync(secret, ct);
        logger.LogInformation("Created mirrored credential Secret {Name} in velero namespace", mirroredName);
      }
      catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
      {
        logger.LogDebug("Mirrored secret {Name} already exists (concurrent create)", mirroredName);
      }
    }
    else
    {
      // Re-apply to pick up credential rotation.
      existing.Data = desiredData;
      existing.Metadata.Labels = labels;
      await client.UpdateAsync(existing, ct);
      logger.LogDebug("Updated mirrored credential Secret {Name} in velero namespace", mirroredName);
    }
  }

  private async Task EnsureBslAsync(
    BackupDestination entity, string bslName, string mirroredSecretName,
    string credKey, string sourceNs, string destName, CancellationToken ct)
  {
    // Build the JSON body for the BSL. We use raw JSON to avoid the KubernetesClient
    // serialization bug that silently drops the spec.config map for external CRD types.
    var configJson = entity.Spec.Config != null && entity.Spec.Config.Count > 0
      ? JsonSerializer.Serialize(entity.Spec.Config)
      : "{}";

    var prefixJson = entity.Spec.Prefix != null
      ? $",\"prefix\":{JsonSerializer.Serialize(entity.Spec.Prefix)}"
      : "";

    var syncPeriodJson = entity.Spec.BackupSyncPeriod != null
      ? $",\"backupSyncPeriod\":{JsonSerializer.Serialize(entity.Spec.BackupSyncPeriod)}"
      : "";

    var bslJson = $$"""
      {
        "apiVersion": "velero.io/v1",
        "kind": "BackupStorageLocation",
        "metadata": {
          "name": "{{bslName}}",
          "namespace": "{{VeleroNamespace}}",
          "labels": {
            "app.kubernetes.io/managed-by": "surrealdb-operator",
            "surrealdb.io/destination-namespace": "{{sourceNs}}",
            "surrealdb.io/destination-name": "{{destName}}"
          }
        },
        "spec": {
          "provider": {{JsonSerializer.Serialize(entity.Spec.Provider)}},
          "objectStorage": {
            "bucket": {{JsonSerializer.Serialize(entity.Spec.Bucket)}}{{prefixJson}}
          },
          "config": {{configJson}},
          "credential": {
            "name": {{JsonSerializer.Serialize(mirroredSecretName)}},
            "key": {{JsonSerializer.Serialize(credKey)}}
          }{{syncPeriodJson}}
        }
      }
      """;

    logger.LogInformation("Applying BSL {Name} in velero namespace", bslName);
    try
    {
      await customObjects.PatchNamespacedCustomObjectAsync(
        new V1Patch(bslJson, V1Patch.PatchType.ApplyPatch),
        "velero.io", "v1", VeleroNamespace, "backupstoragelocations", bslName,
        fieldManager: "surrealdb-operator", force: true,
        cancellationToken: ct);
      logger.LogInformation("Successfully applied BSL {Name}", bslName);
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to apply BSL {Name}", bslName);
      throw;
    }
  }

  private async Task<string?> GetBslPhaseAsync(string bslName, CancellationToken ct)
  {
    try
    {
      var raw = await customObjects.GetNamespacedCustomObjectAsync(
        "velero.io", "v1", VeleroNamespace, "backupstoragelocations", bslName,
        cancellationToken: ct);
      var json = raw.ToString() ?? "{}";
      using var doc = JsonDocument.Parse(json);
      if (doc.RootElement.TryGetProperty("status", out var status) &&
          status.TryGetProperty("phase", out var phase))
        return phase.GetString();
      return null;
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      return null;
    }
  }

  private async Task<V1Secret?> GetSecretInVeleroAsync(string name, CancellationToken ct)
  {
    try
    {
      return await client.GetAsync<V1Secret>(name, VeleroNamespace, ct);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      return null;
    }
  }

  private async Task DeleteVeleroResourceAsync(string bslName, string mirroredSecretName, CancellationToken ct)
  {
    // Delete BSL
    try
    {
      await customObjects.DeleteNamespacedCustomObjectAsync(
        "velero.io", "v1", VeleroNamespace, "backupstoragelocations", bslName,
        cancellationToken: ct);
      logger.LogInformation("Deleted BSL {Name} from velero namespace", bslName);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("BSL {Name} already gone", bslName);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Error deleting BSL {Name}", bslName);
    }

    // Delete mirrored credential Secret
    try
    {
      var secret = await client.GetAsync<V1Secret>(mirroredSecretName, VeleroNamespace, ct);
      if (secret != null)
      {
        await client.DeleteAsync(secret, ct);
        logger.LogInformation("Deleted mirrored credential Secret {Name} from velero namespace", mirroredSecretName);
      }
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("Mirrored secret {Name} already gone", mirroredSecretName);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Error deleting mirrored secret {Name}", mirroredSecretName);
    }
  }

  // ─── Name helpers ──────────────────────────────────────────────────────────

  /// <summary>Returns the BSL name in the velero namespace: "{sourceNs}-{destName}".</summary>
  public static string GetBslName(string sourceNs, string destName) =>
    $"{sourceNs}-{destName}";

  /// <summary>Returns the mirrored credential Secret name in the velero namespace.</summary>
  public static string GetMirroredSecretName(string sourceNs, string destName) =>
    $"{sourceNs}-{destName}-creds";

  // ─── Status helpers ────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<BackupDestination>> MarkNotReadyAsync(
    BackupDestination entity, string ns, string reason, string message, CancellationToken ct)
  {
    logger.LogWarning("BackupDestination {Namespace}/{Name}: {Message}",
      ns, entity.Metadata.Name, message);
    entity.Status.Ready = false;
    entity.Status.LastValidated = DateTime.UtcNow.ToString("O");
    SetCondition(entity, "Ready", "False", reason, message);
    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<BackupDestination>.Success(entity, RequeueWhileUnavailable);
  }

  private async Task CommitStatusAsync(BackupDestination entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    var name = entity.Metadata.Name;
    var statusJson = JsonSerializer.Serialize(entity.Status, StatusJsonOptions);
    var patchJson = $"{{\"status\":{statusJson}}}";
    logger.LogInformation("CommitStatus BackupDestination {Namespace}/{Name}: {Json}", ns, name, patchJson);
    await customObjects.PatchNamespacedCustomObjectStatusAsync(
      new V1Patch(patchJson, V1Patch.PatchType.MergePatch),
      "surrealdb.io", "v1alpha1", ns, "backupdestinations", name,
      cancellationToken: ct);
  }

  private static void SetCondition(
    BackupDestination entity, string type, string status, string reason, string message)
  {
    entity.Status.Conditions ??= [];
    var idx = entity.Status.Conditions.FindIndex(c => c.Type == type);
    var existing = idx >= 0 ? entity.Status.Conditions[idx] : null;
    var transitionTime = existing?.Status == status ? existing.LastTransitionTime : DateTime.UtcNow;
    var condition = new V1Condition
    {
      Type = type,
      Status = status,
      Reason = reason,
      Message = message,
      LastTransitionTime = transitionTime,
    };
    if (idx >= 0)
      entity.Status.Conditions[idx] = condition;
    else
      entity.Status.Conditions.Add(condition);
  }
}
