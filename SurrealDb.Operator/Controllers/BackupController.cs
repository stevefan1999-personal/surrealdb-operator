using System.Net;
using System.Security.Cryptography;
using System.Text;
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

[EntityRbac(typeof(Backup), Verbs = RbacVerb.All)]
[EntityRbac(typeof(BackupDestination), Verbs = RbacVerb.Get)]
[EntityRbac(typeof(SurrealDbCluster), Verbs = RbacVerb.Get)]
[EntityRbac(typeof(V1Deployment), Verbs = RbacVerb.Get | RbacVerb.Update)]
[EntityRbac(typeof(VeleroBackup), Verbs = RbacVerb.All)]
[EntityRbac(typeof(VeleroDeleteBackupRequest), Verbs = RbacVerb.All)]
public class BackupController(
  IKubernetesClient client,
  IKubernetesCustomObjects customObjects,
  ILogger<BackupController> logger
) : IEntityController<Backup>
{
  private const string VeleroNamespace = "velero";
  private const string FinalizerName = "surrealdb.io/backup-finalizer";

  // Label placed on Velero Backups to allow cross-correlation.
  private const string VeleroBackupLabel = "surrealdb.io/backup";
  private const string VeleroScheduleLabelKey = "velero.io/schedule-name";

  private static readonly TimeSpan ShortRequeue = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan NormalRequeue = TimeSpan.FromMinutes(5);
  private static readonly TimeSpan BackupTimeout = TimeSpan.FromHours(1);

  // JSON options for status serialization: camelCase keys + skip nulls.
  private static readonly JsonSerializerOptions StatusJsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public async Task<ReconciliationResult<Backup>> ReconcileAsync(
    Backup entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";

    // Ensure finalizer for cross-namespace Velero Backup cleanup.
    if (entity.Metadata.Finalizers == null || !entity.Metadata.Finalizers.Contains(FinalizerName))
    {
      entity.Metadata.Finalizers ??= [];
      entity.Metadata.Finalizers.Add(FinalizerName);
      await client.UpdateAsync(entity, ct);
    }

    // Re-fetch conditions via raw API to get accurate camelCase deserialization.
    entity.Status.Conditions = await FetchConditionsAsync(entity.Metadata.Name, ns, ct);

    var condSummary = entity.Status.Conditions == null
      ? "null"
      : string.Join(", ", entity.Status.Conditions.Select(c => $"{c.Type}={c.Status}"));
    logger.LogInformation("Reconciling Backup {Namespace}/{Name} conditions=[{Conditions}]",
      ns, entity.Metadata.Name, condSummary);

    // Terminal states — requeue slowly for periodic checks only.
    if (HasCondition(entity, Backup.ConditionType.Failed, "True"))
      return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
    if (HasCondition(entity, Backup.ConditionType.Expired, "True"))
      return ReconciliationResult<Backup>.Success(entity, NormalRequeue);

    if (HasCondition(entity, Backup.ConditionType.Complete, "True") || entity.Status.CompletedAt.HasValue)
      return await ReconcileActiveAsync(entity, ns, ct);
    if (HasCondition(entity, Backup.ConditionType.Synchronizing, "True"))
      return await ReconcileInProgressAsync(entity, ns, ct);
    if (entity.Status.StartedAt.HasValue)
      return await RecoverInFlightBackupAsync(entity, ns, ct);

    return await ReconcileWaitingAsync(entity, ns, ct);
  }

  public async Task<ReconciliationResult<Backup>> DeletedAsync(
    Backup entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    logger.LogInformation("Backup {Namespace}/{Name} deleted — firing DeleteBackupRequest if needed",
      ns, entity.Metadata.Name);

    if (!string.IsNullOrEmpty(entity.Status.VeleroBackupName))
      await FireDeleteBackupRequestAsync(entity.Status.VeleroBackupName, entity.Metadata.Name, ct);

    return ReconciliationResult<Backup>.Success(entity);
  }

  // ─── Waiting ──────────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Backup>> ReconcileWaitingAsync(
    Backup entity, string ns, CancellationToken ct)
  {
    // Resolve destination.
    var destination = await client.GetAsync<BackupDestination>(entity.Spec.DestinationRef.Name, ns, ct);
    if (destination == null)
      return await FailAsync(entity, $"BackupDestination '{entity.Spec.DestinationRef.Name}' not found", ct);

    if (!destination.Status.Ready || string.IsNullOrEmpty(destination.Status.BslName))
    {
      logger.LogInformation("Backup {Name}: destination not ready, requeueing", entity.Metadata.Name);
      return ReconciliationResult<Backup>.Success(entity, ShortRequeue);
    }

    // Resolve cluster.
    var cluster = await client.GetAsync<SurrealDbCluster>(entity.Spec.ClusterRef.Name, ns, ct);
    if (cluster == null)
      return await FailAsync(entity, $"SurrealDbCluster '{entity.Spec.ClusterRef.Name}' not found", ct);

    if (cluster.Spec.Storage.Backend == StorageBackend.Memory)
      return await FailAsync(entity, "Backup not supported for memory backend", ct);

    // NOTE: We deliberately do NOT scale the Deployment to 0 before backup.
    // Velero's File-System Backup (Kopia) requires the source pod to be RUNNING with
    // the PVC mounted — scaling to 0 unmounts the volume and skips PodVolumeBackup
    // creation entirely. RocksDB's WAL replay handles the small inconsistency window
    // on restore. For stricter consistency users may add Velero exec pre/post hooks
    // via pod annotations on the SurrealDB Deployment template.

    // Build and create Velero Backup in the velero namespace.
    var veleroBackupName = BuildVeleroBackupName(ns, entity.Metadata.Name, entity.Metadata.Uid ?? "");
    try
    {
      await CreateVeleroBackupAsync(entity, cluster, destination.Status.BslName, veleroBackupName, ns, ct);
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to create Velero Backup {Name}", veleroBackupName);
      return await FailAsync(entity, $"Failed to create Velero Backup: {ex.Message}", ct);
    }

    SetCondition(entity, Backup.ConditionType.Synchronizing, "True", "BackupStarted", "Backup is in progress");
    entity.Status.StartedAt ??= DateTime.UtcNow;
    entity.Status.Message = "Backup in progress";
    entity.Status.VeleroBackupName = veleroBackupName;
    entity.Status.SnapshotId = veleroBackupName;

    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, ShortRequeue);
  }

  // ─── InProgress ───────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Backup>> ReconcileInProgressAsync(
    Backup entity, string ns, CancellationToken ct)
  {
    // Timeout guard.
    if (entity.Status.StartedAt.HasValue &&
        DateTime.UtcNow - entity.Status.StartedAt.Value > BackupTimeout)
    {
      var clusterForUnfreeze = await client.GetAsync<SurrealDbCluster>(entity.Spec.ClusterRef.Name, ns, ct);
      if (clusterForUnfreeze != null)
        await UnfreezeDeploymentIfNeededAsync(clusterForUnfreeze, ns, ct);

      if (!string.IsNullOrEmpty(entity.Status.VeleroBackupName))
        await FireDeleteBackupRequestAsync(entity.Status.VeleroBackupName, entity.Metadata.Name, ct);

      return await FailAsync(entity, "Backup timed out after 60 minutes", ct);
    }

    if (string.IsNullOrEmpty(entity.Status.VeleroBackupName))
      return await ReconcileWaitingAsync(entity, ns, ct);

    var (phase, veleroStatus) = await GetVeleroBackupPhaseAsync(entity.Status.VeleroBackupName, ct);

    // Map Velero phase → our conditions.
    return phase switch
    {
      VeleroBackup.Phases.Completed => await CompleteBackupAsync(entity, ns, veleroStatus, ct),
      VeleroBackup.Phases.Failed
        or VeleroBackup.Phases.PartiallyFailed
        or VeleroBackup.Phases.FailedValidation => await HandleVeleroFailureAsync(entity, ns, phase, veleroStatus, ct),
      _ => ReconciliationResult<Backup>.Success(entity, ShortRequeue),
    };
  }

  private async Task<ReconciliationResult<Backup>> RecoverInFlightBackupAsync(
    Backup entity, string ns, CancellationToken ct)
  {
    if (string.IsNullOrEmpty(entity.Status.VeleroBackupName))
    {
      logger.LogInformation(
        "Backup {Namespace}/{Name} has startedAt but no veleroBackupName; restarting",
        ns, entity.Metadata.Name);
      return await ReconcileWaitingAsync(entity, ns, ct);
    }

    var (phase, veleroStatus) = await GetVeleroBackupPhaseAsync(entity.Status.VeleroBackupName, ct);
    if (phase == null)
    {
      // Velero Backup gone; restart.
      logger.LogInformation("Backup {Namespace}/{Name}: Velero Backup not found; restarting", ns, entity.Metadata.Name);
      entity.Status.VeleroBackupName = null;
      entity.Status.StartedAt = null;
      return await ReconcileWaitingAsync(entity, ns, ct);
    }

    if (phase == VeleroBackup.Phases.Completed)
      return await CompleteBackupAsync(entity, ns, veleroStatus, ct);
    if (phase is VeleroBackup.Phases.Failed or VeleroBackup.Phases.PartiallyFailed or VeleroBackup.Phases.FailedValidation)
      return await HandleVeleroFailureAsync(entity, ns, phase, veleroStatus, ct);

    // Still in progress — restore Synchronizing condition.
    SetCondition(entity, Backup.ConditionType.Synchronizing, "True", "BackupResumed", "Backup is still in progress");
    entity.Status.Message = "Backup in progress";
    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, ShortRequeue);
  }

  // ─── Active ───────────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Backup>> ReconcileActiveAsync(
    Backup entity, string ns, CancellationToken ct)
  {
    if (entity.Spec.ExpiresAt.HasValue && entity.Spec.ExpiresAt.Value < DateTime.UtcNow)
    {
      SetCondition(entity, Backup.ConditionType.Expired, "True", "BackupExpired", "Backup has expired");
      entity.Status.Message = "Backup has expired";
      await CommitStatusAsync(entity, ct);
      return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
    }

    await VerifyBackupDataAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
  }

  private async Task VerifyBackupDataAsync(Backup entity, CancellationToken ct)
  {
    if (string.IsNullOrEmpty(entity.Status.VeleroBackupName))
    {
      SetCondition(entity, Backup.ConditionType.DataVerified, "False", "SnapshotNotFound",
        "No Velero Backup name recorded; data cannot be verified");
      await CommitStatusAsync(entity, ct);
      return;
    }

    var (phase, _) = await GetVeleroBackupPhaseAsync(entity.Status.VeleroBackupName, ct);

    if (phase == null)
    {
      logger.LogWarning("Backup {Name}: Velero Backup {VeleroName} not found — data may have been deleted",
        entity.Metadata.Name, entity.Status.VeleroBackupName);
      SetCondition(entity, Backup.ConditionType.DataVerified, "False", "SnapshotNotFound",
        $"Velero Backup '{entity.Status.VeleroBackupName}' not found in velero namespace");
      entity.Status.Message = "Backup data not found in Velero";
      await CommitStatusAsync(entity, ct);
      return;
    }

    if (phase != VeleroBackup.Phases.Completed)
    {
      SetCondition(entity, Backup.ConditionType.DataVerified, "False", "SnapshotIncomplete",
        $"Velero Backup '{entity.Status.VeleroBackupName}' phase is '{phase}', not Completed");
      await CommitStatusAsync(entity, ct);
      return;
    }

    SetCondition(entity, Backup.ConditionType.DataVerified, "True", "SnapshotExists",
      $"Velero Backup '{entity.Status.VeleroBackupName}' exists with phase=Completed");
    await CommitStatusAsync(entity, ct);
  }

  // ─── Completion / failure ─────────────────────────────────────────────────

  private async Task<ReconciliationResult<Backup>> CompleteBackupAsync(
    Backup entity, string ns, VeleroBackupStatusSnapshot? veleroStatus, CancellationToken ct)
  {
    SetCondition(entity, Backup.ConditionType.Complete, "True", "BackupComplete", "Backup completed successfully");
    SetCondition(entity, Backup.ConditionType.Synchronizing, "False", "BackupComplete", "Backup completed successfully");
    entity.Status.CompletedAt ??= veleroStatus?.CompletionTimestamp ?? DateTime.UtcNow;
    entity.Status.Message = "Backup completed successfully";
    entity.Status.VeleroPhase = VeleroBackup.Phases.Completed;

    if (veleroStatus != null)
    {
      entity.Status.Warnings = veleroStatus.Warnings;
      entity.Status.Errors = veleroStatus.Errors;
      entity.Status.ItemsBackedUp = veleroStatus.ItemsBackedUp;
      entity.Status.TotalItems = veleroStatus.TotalItems;
    }

    // Restore RocksDB Deployment replicas.
    var cluster = await client.GetAsync<SurrealDbCluster>(entity.Spec.ClusterRef.Name, ns, ct);
    if (cluster != null)
      await UnfreezeDeploymentIfNeededAsync(cluster, ns, ct);

    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
  }

  private async Task<ReconciliationResult<Backup>> HandleVeleroFailureAsync(
    Backup entity, string ns, string phase, VeleroBackupStatusSnapshot? veleroStatus, CancellationToken ct)
  {
    var reason = veleroStatus?.FailureReason ?? phase;

    // Restore RocksDB Deployment replicas on failure too.
    var cluster = await client.GetAsync<SurrealDbCluster>(entity.Spec.ClusterRef.Name, ns, ct);
    if (cluster != null)
      await UnfreezeDeploymentIfNeededAsync(cluster, ns, ct);

    return await FailAsync(entity, $"Velero Backup {phase}: {reason}", ct);
  }

  // ─── Velero Backup creation ───────────────────────────────────────────────

  private async Task CreateVeleroBackupAsync(
    Backup entity, SurrealDbCluster cluster, string bslName,
    string veleroBackupName, string sourceNs, CancellationToken ct)
  {
    // Compute TTL from expiresAt, defaulting to 720h (30 days) + 7d safety margin.
    string ttl;
    if (entity.Spec.ExpiresAt.HasValue)
    {
      var remaining = entity.Spec.ExpiresAt.Value - DateTime.UtcNow + TimeSpan.FromDays(7);
      if (remaining < TimeSpan.FromMinutes(5)) remaining = TimeSpan.FromDays(37);
      ttl = $"{(long)remaining.TotalHours}h0m0s";
    }
    else
    {
      ttl = "888h0m0s"; // 37 days
    }

    // Build label selector based on backend.
    // NOTE: We hand-build JSON via JsonSerializer rather than raw interpolated strings
    // because the JSON contains literal "}}" that conflicts with $$ interpolation grammar.
    string labelSelectorJson;
    if (cluster.Spec.Storage.Backend == StorageBackend.TiKV)
    {
      var tikvGroupName = TikvReconciler.GetTiKVGroupName(cluster.Metadata.Name);
      // Use OR selectors to cover both the SurrealDB app and the TiKV storage pods.
      var orSelectors = new[]
      {
        new { matchLabels = new Dictionary<string, string> { ["app.kubernetes.io/instance"] = cluster.Metadata.Name } },
        new { matchLabels = new Dictionary<string, string> { ["pingcap.com/cluster"] = tikvGroupName } },
      };
      labelSelectorJson = "\"orLabelSelectors\": " + JsonSerializer.Serialize(orSelectors, StatusJsonOptions);
    }
    else
    {
      var ls = new { matchLabels = new Dictionary<string, string> { ["app.kubernetes.io/instance"] = cluster.Metadata.Name } };
      labelSelectorJson = "\"labelSelector\": " + JsonSerializer.Serialize(ls, StatusJsonOptions);
    }

    var backupJson = $$"""
      {
        "apiVersion": "velero.io/v1",
        "kind": "Backup",
        "metadata": {
          "name": "{{veleroBackupName}}",
          "namespace": "{{VeleroNamespace}}",
          "labels": {
            "app.kubernetes.io/managed-by": "surrealdb-operator",
            "surrealdb.io/backup": "{{entity.Metadata.Name}}",
            "surrealdb.io/backup-namespace": "{{sourceNs}}"
          }
        },
        "spec": {
          "includedNamespaces": ["{{sourceNs}}"],
          {{labelSelectorJson}},
          "defaultVolumesToFsBackup": true,
          "snapshotVolumes": false,
          "storageLocation": "{{bslName}}",
          "ttl": "{{ttl}}"
        }
      }
      """;

    logger.LogInformation("Creating Velero Backup {Name} in velero namespace for Backup {BackupName}",
      veleroBackupName, entity.Metadata.Name);

    try
    {
      await customObjects.CreateAsync(
        JsonSerializer.Deserialize<object>(backupJson),
        "velero.io", "v1", VeleroNamespace, "backups",
        cancellationToken: ct);
      logger.LogInformation("Created Velero Backup {Name}", veleroBackupName);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
    {
      logger.LogDebug("Velero Backup {Name} already exists (concurrent create)", veleroBackupName);
    }
  }

  private async Task FireDeleteBackupRequestAsync(
    string veleroBackupName, string requestSuffix, CancellationToken ct)
  {
    var dbrName = $"{veleroBackupName}-del";
    var dbrJson = $$"""
      {
        "apiVersion": "velero.io/v1",
        "kind": "DeleteBackupRequest",
        "metadata": {
          "name": "{{dbrName}}",
          "namespace": "{{VeleroNamespace}}",
          "labels": {
            "app.kubernetes.io/managed-by": "surrealdb-operator"
          }
        },
        "spec": {
          "backupName": "{{veleroBackupName}}"
        }
      }
      """;

    logger.LogInformation("Creating DeleteBackupRequest {Name} for Velero Backup {BackupName}",
      dbrName, veleroBackupName);
    try
    {
      await customObjects.CreateAsync(
        JsonSerializer.Deserialize<object>(dbrJson),
        "velero.io", "v1", VeleroNamespace, "deletebackuprequests",
        cancellationToken: ct);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
    {
      logger.LogDebug("DeleteBackupRequest {Name} already exists", dbrName);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Failed to create DeleteBackupRequest for {BackupName}", veleroBackupName);
    }
  }

  // ─── Velero status reading ────────────────────────────────────────────────

  private async Task<(string? Phase, VeleroBackupStatusSnapshot? Status)> GetVeleroBackupPhaseAsync(
    string veleroBackupName, CancellationToken ct)
  {
    try
    {
      var raw = await customObjects.GetAsync(
        "velero.io", "v1", VeleroNamespace, "backups", veleroBackupName,
        cancellationToken: ct);
      var json = raw.ToString() ?? "{}";
      using var doc = JsonDocument.Parse(json);
      if (!doc.RootElement.TryGetProperty("status", out var statusEl))
        return (null, null);

      var phase = statusEl.TryGetProperty("phase", out var phaseEl) && phaseEl.ValueKind != JsonValueKind.Null ? phaseEl.GetString() : null;
      var snapshot = new VeleroBackupStatusSnapshot
      {
        Phase = phase,
        FailureReason = statusEl.TryGetProperty("failureReason", out var fr) && fr.ValueKind != JsonValueKind.Null ? fr.GetString() : null,
        Warnings = statusEl.TryGetProperty("warnings", out var w) && w.ValueKind != JsonValueKind.Null ? w.GetInt32() : null,
        Errors = statusEl.TryGetProperty("errors", out var e) && e.ValueKind != JsonValueKind.Null ? e.GetInt32() : null,
        CompletionTimestamp = statusEl.TryGetProperty("completionTimestamp", out var ts) && ts.ValueKind != JsonValueKind.Null
          ? ts.GetDateTime()
          : null,
        ItemsBackedUp = statusEl.TryGetProperty("progress", out var prog) && prog.ValueKind == JsonValueKind.Object &&
                        prog.TryGetProperty("itemsBackedUp", out var ib) && ib.ValueKind != JsonValueKind.Null ? ib.GetInt32() : null,
        TotalItems = statusEl.TryGetProperty("progress", out var prog2) && prog2.ValueKind == JsonValueKind.Object &&
                     prog2.TryGetProperty("totalItems", out var ti) && ti.ValueKind != JsonValueKind.Null ? ti.GetInt32() : null,
      };
      return (phase, snapshot);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      return (null, null);
    }
  }

  // ─── Deployment freeze/unfreeze (RocksDB) ────────────────────────────────

  private async Task FreezeDeploymentAsync(SurrealDbCluster cluster, string? ns, CancellationToken ct)
  {
    var depName = KubernetesExtensions.GetDeploymentName(cluster.Metadata.Name);
    for (var attempt = 0; attempt < 2; attempt++)
    {
      var deployment = await client.GetAsync<V1Deployment>(depName, ns, ct);
      if (deployment is not { Spec.Replicas: > 0 })
        return;
      try
      {
        deployment.Spec.Replicas = 0;
        await client.UpdateAsync(deployment, ct);
        logger.LogInformation("Scaled Deployment {Name} to 0 for backup freeze", depName);
        return;
      }
      catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict && attempt == 0)
      {
        logger.LogDebug("Deployment {Name} update conflict, retrying", depName);
      }
    }
  }

  private async Task UnfreezeDeploymentIfNeededAsync(SurrealDbCluster cluster, string? ns, CancellationToken ct)
  {
    if (cluster.Spec.Storage.Backend != StorageBackend.RocksDb)
      return;

    var depName = KubernetesExtensions.GetDeploymentName(cluster.Metadata.Name);
    var deployment = await client.GetAsync<V1Deployment>(depName, ns, ct);
    if (deployment == null || deployment.Spec.Replicas != 0)
      return;

    deployment.Spec.Replicas = cluster.Spec.Surrealdb.Replicas;
    await client.UpdateAsync(deployment, ct);
    logger.LogInformation("Restored Deployment {Name} to {Replicas} replicas after backup",
      depName, cluster.Spec.Surrealdb.Replicas);
  }

  // ─── Name helpers ─────────────────────────────────────────────────────────

  /// <summary>
  /// Builds a Velero Backup name that is stable for this Backup CR, fits within 253 chars,
  /// and is unique via the first 8 characters of the SHA-1 of the Backup's UID.
  /// Format: "{sourceNs}-{backupName}-{shortHash}"
  /// </summary>
  public static string BuildVeleroBackupName(string sourceNs, string backupName, string uid)
  {
    var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(uid)))[..8].ToLowerInvariant();
    var suffix = $"-{hash}";
    var prefix = $"{sourceNs}-{backupName}";
    var maxLen = 253 - suffix.Length;
    if (prefix.Length > maxLen) prefix = prefix[..maxLen];
    return (prefix + suffix).ToLowerInvariant();
  }

  // ─── Shared helpers ───────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Backup>> FailAsync(
    Backup entity, string message, CancellationToken ct)
  {
    logger.LogWarning("Backup {Namespace}/{Name} failed: {Message}",
      entity.Metadata.NamespaceProperty, entity.Metadata.Name, message);
    SetCondition(entity, Backup.ConditionType.Failed, "True", "BackupFailed", message);
    entity.Status.Message = message;
    entity.Status.CompletedAt ??= DateTime.UtcNow;
    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
  }

  private async Task CommitStatusAsync(Backup entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    var name = entity.Metadata.Name;
    var statusJson = JsonSerializer.Serialize(entity.Status, StatusJsonOptions);
    var patchJson = $"{{\"status\":{statusJson}}}";
    logger.LogInformation("CommitStatus Backup {Namespace}/{Name}: {Json}", ns, name, patchJson);
    await customObjects.PatchStatusAsync(
      new V1Patch(patchJson, V1Patch.PatchType.MergePatch),
      "surrealdb.io", "v1alpha1", ns, "backups", name,
      cancellationToken: ct);
    var verify = await FetchConditionsAsync(name, ns, ct);
    logger.LogInformation("PostCommitVerify Backup {Namespace}/{Name}: conditions=[{Cond}]",
      ns, name,
      verify == null ? "null" : string.Join(", ", verify.Select(c => $"{c.Type}={c.Status}")));
  }

  private async Task<List<V1Condition>?> FetchConditionsAsync(
    string name, string ns, CancellationToken ct)
  {
    var raw = await customObjects.GetAsync(
      "surrealdb.io", "v1alpha1", ns, "backups", name,
      cancellationToken: ct);
    var json = raw.ToString() ?? "{}";
    using var doc = JsonDocument.Parse(json);
    if (!doc.RootElement.TryGetProperty("status", out var statusEl)) return null;
    if (!statusEl.TryGetProperty("conditions", out var condEl)) return null;
    if (condEl.ValueKind != JsonValueKind.Array) return null;
    return JsonSerializer.Deserialize<List<V1Condition>>(condEl.GetRawText(), StatusJsonOptions);
  }

  private static bool HasCondition(Backup entity, string type, string status) =>
    entity.Status.Conditions?.Any(c => c.Type == type && c.Status == status) == true;

  private static void SetCondition(
    Backup entity, string type, string status, string reason, string message)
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

  // ─── Inner types ──────────────────────────────────────────────────────────

  private sealed class VeleroBackupStatusSnapshot
  {
    public string? Phase { get; init; }
    public string? FailureReason { get; init; }
    public int? Warnings { get; init; }
    public int? Errors { get; init; }
    public DateTime? CompletionTimestamp { get; init; }
    public int? ItemsBackedUp { get; init; }
    public int? TotalItems { get; init; }
  }
}
