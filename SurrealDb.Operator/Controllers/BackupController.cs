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

[EntityRbac(typeof(Backup), Verbs = RbacVerb.All)]
[EntityRbac(typeof(BackupDestination), Verbs = RbacVerb.Get)]
[EntityRbac(typeof(SurrealDbCluster), Verbs = RbacVerb.Get)]
[EntityRbac(typeof(V1Deployment), Verbs = RbacVerb.Get | RbacVerb.Update)]
[EntityRbac(typeof(V1PersistentVolumeClaim), Verbs = RbacVerb.List)]
[EntityRbac(typeof(ReplicationSource), Verbs = RbacVerb.All)]
public class BackupController(
  IKubernetesClient client,
  ICustomObjectsOperations customObjects,
  ILogger<BackupController> logger
) : IEntityController<Backup>
{
  // Label placed on owned ReplicationSources to allow listing them by backup name.
  private const string BackupLabel = "surrealdb.io/backup";

  private static readonly TimeSpan ShortRequeue = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan NormalRequeue = TimeSpan.FromMinutes(5);
  private static readonly TimeSpan BackupTimeout = TimeSpan.FromHours(1);

  public async Task<ReconciliationResult<Backup>> ReconcileAsync(
    Backup entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";

    // KubeOps/Newtonsoft cannot deserialize List<V1Condition> from watch-stream entities
    // because [JsonPropertyName] (STJ) is invisible to Newtonsoft, and K8s only stores
    // the camelCase key "conditions". We fetch conditions via the raw API + STJ to get
    // accurate routing without losing other in-memory status fields (startedAt, etc.).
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

  public Task<ReconciliationResult<Backup>> DeletedAsync(
    Backup entity, CancellationToken ct)
  {
    logger.LogInformation("Backup {Namespace}/{Name} deleted",
      entity.Metadata.NamespaceProperty, entity.Metadata.Name);
    // Owner references on ReplicationSources handle cascading delete automatically.
    return Task.FromResult(ReconciliationResult<Backup>.Success(entity));
  }

  // ─── Waiting ──────────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Backup>> ReconcileWaitingAsync(
    Backup entity, string? ns, CancellationToken ct)
  {
    var destination = await client.GetAsync<BackupDestination>(entity.Spec.DestinationRef.Name, ns, ct);
    if (destination == null)
      return await FailAsync(entity,
        $"BackupDestination '{entity.Spec.DestinationRef.Name}' not found", ct);

    if (!destination.Status.Ready)
    {
      logger.LogInformation("Backup {Name}: destination not ready, requeueing", entity.Metadata.Name);
      return ReconciliationResult<Backup>.Success(entity, ShortRequeue);
    }

    var cluster = await client.GetAsync<SurrealDbCluster>(entity.Spec.ClusterRef.Name, ns, ct);
    if (cluster == null)
      return await FailAsync(entity,
        $"SurrealDbCluster '{entity.Spec.ClusterRef.Name}' not found", ct);

    if (cluster.Spec.Storage.Backend == StorageBackend.Memory)
      return await FailAsync(entity, "Backup not supported for memory backend", ct);

    SetCondition(entity, Backup.ConditionType.Synchronizing, "True", "BackupStarted", "Backup is in progress");
    entity.Status.StartedAt ??= DateTime.UtcNow;
    entity.Status.Message = "Backup in progress";

    try
    {
      switch (cluster.Spec.Storage.Backend)
      {
        case StorageBackend.RocksDb:
          await FreezeDeploymentAsync(cluster, ns, ct);
          await EnsureReplicationSourceAsync(entity, entity.Metadata.Name,
            $"{cluster.Metadata.Name}-data", destination, ns, ct);
          break;

        case StorageBackend.TiKV:
          await EnsureTikvReplicationSourcesAsync(entity, cluster, destination, ns, ct);
          break;
      }
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogWarning("VolSync not installed — cannot create ReplicationSource for Backup {Name}",
        entity.Metadata.Name);
      // Deployment may already be frozen; restore before failing.
      await UnfreezeDeploymentIfNeededAsync(cluster, ns, ct);
      return await FailAsync(entity,
        "VolSync CRDs not installed. Deploy VolSync to enable backups.", ct);
    }

    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, ShortRequeue);
  }

  private async Task FreezeDeploymentAsync(SurrealDbCluster cluster, string? ns, CancellationToken ct)
  {
    var depName = KubernetesExtensions.GetDeploymentName(cluster.Metadata.Name);
    // Retry once on 409 Conflict — the Deployment may have been updated concurrently
    // (e.g., by the SurrealDbClusterController) between our GetAsync and UpdateAsync.
    for (var attempt = 0; attempt < 2; attempt++)
    {
      var deployment = await client.GetAsync<V1Deployment>(depName, ns, ct);
      // Skip if already at 0 (idempotent on retry) or if deployment not found.
      if (deployment is not { Spec.Replicas: > 0 })
        return;

      try
      {
        deployment.Spec.Replicas = 0;
        await client.UpdateAsync(deployment, ct);
        logger.LogInformation("Scaled Deployment {Name} to 0 for backup freeze", depName);
        return;
      }
      catch (HttpOperationException ex) when (
        ex.Response.StatusCode == HttpStatusCode.Conflict && attempt == 0)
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

    // Restore to the desired replica count from the cluster spec.
    var desired = cluster.Spec.Surrealdb.Replicas;
    deployment.Spec.Replicas = desired;
    await client.UpdateAsync(deployment, ct);
    logger.LogInformation("Restored Deployment {Name} to {Replicas} replicas after backup", depName, desired);
  }

  private async Task EnsureTikvReplicationSourcesAsync(
    Backup entity, SurrealDbCluster cluster, BackupDestination destination, string? ns, CancellationToken ct)
  {
    var tidbClusterName = TikvReconciler.GetTiKVGroupName(cluster.Metadata.Name);
    // TiDB Operator v2 uses random pod suffixes rather than StatefulSet ordinals, so we
    // cannot construct PVC names by index. Discover them by label instead.
    var pvcs = await client.ListAsync<V1PersistentVolumeClaim>(
      ns,
      labelSelector: $"pingcap.com/component=tikv,pingcap.com/cluster={tidbClusterName},pingcap.com/volume-name=data",
      cancellationToken: ct);
    for (var i = 0; i < pvcs.Count; i++)
    {
      var rsName = $"{entity.Metadata.Name}-{i}";
      await EnsureReplicationSourceAsync(entity, rsName, pvcs[i].Metadata.Name, destination, ns, ct);
    }
  }

  private async Task EnsureReplicationSourceAsync(
    Backup entity, string rsName, string sourcePvc,
    BackupDestination destination, string? ns, CancellationToken ct)
  {
    var existing = await client.GetAsync<ReplicationSource>(rsName, ns, ct);
    if (existing == null)
    {
      var createDesired = BuildReplicationSource(entity, rsName, sourcePvc, destination, ns, includeTrigger: false);
      try
      {
        await client.CreateAsync(createDesired, ct);
        logger.LogInformation("Created ReplicationSource {Namespace}/{Name}", ns, rsName);
      }
      catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
      {
        // Race between GetAsync returning null and CreateAsync — RS was created concurrently.
        // Treat as idempotent: the existing RS is already correct.
        logger.LogDebug("ReplicationSource {Namespace}/{Name} already exists (concurrent create), skipping", ns, rsName);
      }

      // Do not set trigger.manual during create: the typed client drops copyMethod, and VolSync
      // may start a sync immediately with an incomplete spec. Patch both fields atomically once
      // the object exists so the first manual sync sees the final spec.
      await PatchReplicationSourceAsync(
        rsName, destination, ns ?? string.Empty, entity.Metadata.Name, ct);
      return;
    }

    var desired = BuildReplicationSource(entity, rsName, sourcePvc, destination, ns, includeTrigger: true);
    // Skip spec update if trigger already matches — avoids 409 race with VolSync controller.
    // Still patch copyMethod: it is silently dropped by the k8s serialization pipeline and
    // must be applied separately regardless of whether we updated the rest of the spec.
    if (existing.Spec.Trigger?.Manual == desired.Spec.Trigger?.Manual)
    {
      await PatchCopyMethodAsync(rsName, destination, ns ?? string.Empty, ct);
      return;
    }

    // Re-fetch to get latest resourceVersion before update.
    var fresh = await client.GetAsync<ReplicationSource>(rsName, ns, ct);
    if (fresh == null) return;
    fresh.Spec = desired.Spec;
    await client.UpdateAsync(fresh, ct);

    // copyMethod is silently dropped by the k8s serialization pipeline when creating/updating
    // custom resources via KubeOps. Apply a JSON merge patch directly through the raw client
    // to ensure VolSync receives the required field.
    await PatchCopyMethodAsync(rsName, destination, ns ?? string.Empty, ct);
  }

  private async Task PatchReplicationSourceAsync(
    string rsName, BackupDestination destination, string ns, string? manualTrigger, CancellationToken ct)
  {
    var triggerJson = manualTrigger == null
      ? string.Empty
      : $",\"trigger\":{{\"manual\":\"{manualTrigger}\"}}";
    var patchJson = destination.Spec.Method switch
    {
      BackupMethod.Restic => $"{{\"spec\":{{\"restic\":{{\"copyMethod\":\"Direct\"}}{triggerJson}}}}}",
      BackupMethod.Rclone => $"{{\"spec\":{{\"rclone\":{{\"copyMethod\":\"Direct\"}}{triggerJson}}}}}",
      _ => null,
    };
    if (patchJson is null) return;

    logger.LogInformation("Patching ReplicationSource {Namespace}/{Name} with: {Json}", ns, rsName, patchJson);
    try
    {
      await customObjects.PatchNamespacedCustomObjectAsync(
        new V1Patch(patchJson, V1Patch.PatchType.MergePatch),
        "volsync.backube", "v1alpha1", ns,
        "replicationsources", rsName,
        cancellationToken: ct);
      logger.LogInformation("Successfully patched ReplicationSource {Namespace}/{Name}", ns, rsName);
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to patch ReplicationSource {Namespace}/{Name}", ns, rsName);
      throw;
    }
  }

  private async Task PatchCopyMethodAsync(
    string rsName, BackupDestination destination, string ns, CancellationToken ct)
  {
    await PatchReplicationSourceAsync(rsName, destination, ns, manualTrigger: null, ct);
  }

  private static ReplicationSource BuildReplicationSource(
    Backup entity, string rsName, string sourcePvc,
    BackupDestination destination, string? ns, bool includeTrigger)
  {
    var spec = new ReplicationSource.ReplicationSourceSpec
    {
      SourcePVC = sourcePvc,
    };
    if (includeTrigger)
      spec.Trigger = new ReplicationSource.TriggerSpec { Manual = entity.Metadata.Name };

    if (destination.Spec.Method == BackupMethod.Restic && destination.Spec.Restic != null)
    {
      var restic = new ReplicationSource.ResticSpec();
      restic.Repository = destination.Spec.Restic.RepositorySecretRef?.Name;
      restic.PruneIntervalDays = destination.Spec.Restic.PruneIntervalDays;
      restic.CopyMethod = "Direct";
      spec.Restic = restic;
    }
    else if (destination.Spec.Method == BackupMethod.Rclone && destination.Spec.Rclone != null)
    {
      var rclone = new ReplicationSource.RcloneSpec();
      rclone.RcloneConfig = destination.Spec.Rclone.RcloneConfigSecretRef?.Name;
      rclone.RcloneDestPath = destination.Spec.Rclone.DestinationPath;
      rclone.CopyMethod = "Direct";
      spec.Rclone = rclone;
    }

    return new ReplicationSource
    {
      Metadata = new V1ObjectMeta
      {
        Name = rsName,
        NamespaceProperty = ns,
        Labels = new Dictionary<string, string>
        {
          [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
          [BackupLabel] = entity.Metadata.Name,
        },
        OwnerReferences = [CreateOwnerReference(entity)],
      },
      Spec = spec,
    };
  }

  private async Task<ReconciliationResult<Backup>> RecoverInFlightBackupAsync(
    Backup entity, string? ns, CancellationToken ct)
  {
    IList<ReplicationSource> sources;
    try
    {
      sources = await client.ListAsync<ReplicationSource>(
        ns,
        labelSelector: $"{BackupLabel}={entity.Metadata.Name}",
        cancellationToken: ct);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      return await FailAsync(entity, "VolSync CRDs not installed", ct);
    }

    if (sources.Count == 0)
    {
      logger.LogInformation(
        "Backup {Namespace}/{Name} has startedAt={StartedAt:o} but no Synchronizing condition; recreating/ensuring ReplicationSources",
        ns, entity.Metadata.Name, entity.Status.StartedAt);
      return await ReconcileWaitingAsync(entity, ns, ct);
    }

    if (sources.All(rs => rs.Status?.LastManualSync == entity.Metadata.Name))
      return await CompleteBackupAsync(entity, ns, sources, ct);

    logger.LogInformation(
      "Backup {Namespace}/{Name} lost its Synchronizing condition while sync is still running; restoring in-progress status",
      ns, entity.Metadata.Name);
    SetCondition(entity, Backup.ConditionType.Synchronizing, "True", "BackupResumed",
      "Backup is still in progress");
    entity.Status.Message = "Backup in progress";
    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, ShortRequeue);
  }

  // ─── InProgress ───────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Backup>> ReconcileInProgressAsync(
    Backup entity, string? ns, CancellationToken ct)
  {
    if (entity.Status.StartedAt.HasValue &&
        DateTime.UtcNow - entity.Status.StartedAt.Value > BackupTimeout)
    {
      var cluster = await client.GetAsync<SurrealDbCluster>(entity.Spec.ClusterRef.Name, ns, ct);
      if (cluster != null)
        await UnfreezeDeploymentIfNeededAsync(cluster, ns, ct);
      return await FailAsync(entity, "Backup timed out after 60 minutes", ct);
    }

    IList<ReplicationSource> sources;
    try
    {
      sources = await client.ListAsync<ReplicationSource>(
        ns,
        labelSelector: $"{BackupLabel}={entity.Metadata.Name}",
        cancellationToken: ct);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      return await FailAsync(entity, "VolSync CRDs not installed", ct);
    }

    if (sources.Count == 0)
      return ReconciliationResult<Backup>.Success(entity, ShortRequeue);

    // Completion: all owned ReplicationSources have lastManualSync == our trigger token.
    var allComplete = sources.All(rs => rs.Status?.LastManualSync == entity.Metadata.Name);
    if (!allComplete)
      return ReconciliationResult<Backup>.Success(entity, ShortRequeue);

    return await CompleteBackupAsync(entity, ns, sources, ct);
  }

  private async Task<ReconciliationResult<Backup>> CompleteBackupAsync(
    Backup entity, string? ns, IList<ReplicationSource> sources, CancellationToken ct)
  {
    SetCondition(entity, Backup.ConditionType.Complete, "True", "BackupComplete",
      "Backup completed successfully");
    SetCondition(entity, Backup.ConditionType.Synchronizing, "False", "BackupComplete",
      "Backup completed successfully");
    entity.Status.CompletedAt ??= DateTime.UtcNow;
    entity.Status.Message = "Backup completed successfully";
    // Use the first RS name as a stable identifier (snapshotId is RS-specific for Restic).
    entity.Status.SnapshotId = sources[0].Metadata.Name;

    var clusterForUnfreeze = await client.GetAsync<SurrealDbCluster>(entity.Spec.ClusterRef.Name, ns, ct);
    if (clusterForUnfreeze != null)
      await UnfreezeDeploymentIfNeededAsync(clusterForUnfreeze, ns, ct);

    await CommitStatusAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
  }

  // ─── Active ───────────────────────────────────────────────────────────────

  private async Task<ReconciliationResult<Backup>> ReconcileActiveAsync(
    Backup entity, string? ns, CancellationToken ct)
  {
    if (entity.Spec.ExpiresAt.HasValue && entity.Spec.ExpiresAt.Value < DateTime.UtcNow)
    {
      SetCondition(entity, Backup.ConditionType.Expired, "True", "BackupExpired", "Backup has expired");
      entity.Status.Message = "Backup has expired";
      await CommitStatusAsync(entity, ct);
      return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
    }

    await VerifyBackupDataAsync(entity, ns, ct);
    return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
  }

  /// <summary>
  /// Probes whether the owned ReplicationSources still exist and carry a valid
  /// lastManualSync token. Sets <see cref="Backup.ConditionType.DataVerified"/>
  /// accordingly. If no RS is found, the backup data may have been deleted externally.
  /// </summary>
  private async Task VerifyBackupDataAsync(Backup entity, string? ns, CancellationToken ct)
  {
    IList<ReplicationSource> sources;
    try
    {
      sources = await client.ListAsync<ReplicationSource>(
        ns,
        labelSelector: $"{BackupLabel}={entity.Metadata.Name}",
        cancellationToken: ct);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      SetCondition(entity, Backup.ConditionType.DataVerified, "False", "SnapshotNotFound",
        "VolSync CRDs are not installed; cannot verify backup data");
      await CommitStatusAsync(entity, ct);
      return;
    }

    if (sources.Count == 0)
    {
      logger.LogWarning(
        "Backup {Namespace}/{Name}: no ReplicationSources found — data may have been deleted externally",
        ns, entity.Metadata.Name);
      SetCondition(entity, Backup.ConditionType.DataVerified, "False", "SnapshotNotFound",
        "No ReplicationSource found for this backup; data may have been deleted externally");
      entity.Status.Message = "Backup data not found in repository";
      await CommitStatusAsync(entity, ct);
      return;
    }

    var allVerified = sources.All(rs => rs.Status?.LastManualSync == entity.Metadata.Name);
    if (!allVerified)
    {
      SetCondition(entity, Backup.ConditionType.DataVerified, "False", "SnapshotNotFound",
        "One or more ReplicationSources do not have a valid sync record for this backup");
      await CommitStatusAsync(entity, ct);
      return;
    }

    SetCondition(entity, Backup.ConditionType.DataVerified, "True", "SnapshotExists",
      "All ReplicationSources carry a valid sync record confirming data is present");
    await CommitStatusAsync(entity, ct);
  }

  // ─── Helpers ──────────────────────────────────────────────────────────────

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

  // JSON options for status serialization: camelCase keys + skip nulls.
  // KubeOps's UpdateStatusAsync uses a serializer that does not honor [JsonPropertyName]
  // on custom entity types, causing list fields like `conditions` to be sent as "Conditions"
  // which K8s silently prunes. Using the raw API with explicit STJ serialization fixes this.
  private static readonly JsonSerializerOptions StatusJsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  /// <summary>
  /// Persists the in-memory status to K8s via a JSON merge patch on the status subresource.
  /// Uses the raw Kubernetes API to guarantee correct camelCase serialization of all fields,
  /// including <c>conditions</c> (a list of <see cref="V1Condition"/>).
  /// </summary>
  private async Task CommitStatusAsync(Backup entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    var name = entity.Metadata.Name;
    var statusJson = JsonSerializer.Serialize(entity.Status, StatusJsonOptions);
    var patchJson = $"{{\"status\":{statusJson}}}";
    logger.LogInformation("CommitStatus {Namespace}/{Name}: {Json}", ns, name, patchJson);
    await customObjects.PatchNamespacedCustomObjectStatusAsync(
      new V1Patch(patchJson, V1Patch.PatchType.MergePatch),
      "surrealdb.io", "v1alpha1", ns, "backups", name,
      cancellationToken: ct);
    // Immediate read-back to verify conditions were actually persisted.
    var verify = await FetchConditionsAsync(name, ns, ct);
    logger.LogInformation("PostCommitVerify {Namespace}/{Name}: conditions=[{Cond}]",
      ns, name,
      verify == null ? "null" : string.Join(", ", verify.Select(c => $"{c.Type}={c.Status}")));
  }

  /// <summary>
  /// Fetches the current conditions from K8s via the raw API and STJ deserialization,
  /// bypassing KubeOps/Newtonsoft which cannot map the camelCase "conditions" key to
  /// the C# <c>Conditions</c> property when <c>[JsonPropertyName]</c> (STJ) is present.
  /// </summary>
  private async Task<List<V1Condition>?> FetchConditionsAsync(
    string name, string ns, CancellationToken ct)
  {
    var raw = await customObjects.GetNamespacedCustomObjectAsync(
      "surrealdb.io", "v1alpha1", ns, "backups", name,
      cancellationToken: ct);
    // GetNamespacedCustomObjectAsync returns a Newtonsoft JObject. STJ cannot serialize
    // JObject correctly, but JObject.ToString() returns the JSON representation natively.
    var json = raw.ToString() ?? "{}";
    logger.LogInformation("FetchConditions raw-snippet({Name}): {Snippet}", name, json[..Math.Min(500, json.Length)]);
    using var doc = JsonDocument.Parse(json);
    if (!doc.RootElement.TryGetProperty("status", out var statusEl))
    {
      logger.LogInformation("FetchConditions {Name}: no 'status' key in JSON", name);
      return null;
    }
    if (!statusEl.TryGetProperty("conditions", out var condEl))
    {
      logger.LogInformation("FetchConditions {Name}: no 'conditions' in status. Status keys: {Keys}",
        name, string.Join(", ", statusEl.EnumerateObject().Select(p => p.Name)));
      return null;
    }
    if (condEl.ValueKind != JsonValueKind.Array)
    {
      logger.LogInformation("FetchConditions {Name}: conditions ValueKind={Kind}", name, condEl.ValueKind);
      return null;
    }
    var result = JsonSerializer.Deserialize<List<V1Condition>>(condEl.GetRawText(), StatusJsonOptions);
    logger.LogInformation("FetchConditions {Name}: got {Count} conditions", name, result?.Count ?? 0);
    return result;
  }

  private static bool HasCondition(Backup entity, string type, string status) =>
    entity.Status.Conditions?.Any(c => c.Type == type && c.Status == status) == true;

  private static void SetCondition(
    Backup entity, string type, string status, string reason, string message)
  {
    entity.Status.Conditions ??= [];
    var idx = entity.Status.Conditions.FindIndex(c => c.Type == type);
    // Only update LastTransitionTime when the Status value actually changes.
    var existing = idx >= 0 ? entity.Status.Conditions[idx] : null;
    var transitionTime = existing?.Status == status
      ? existing.LastTransitionTime
      : DateTime.UtcNow;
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

  private static V1OwnerReference CreateOwnerReference(Backup entity) =>
    new()
    {
      ApiVersion = entity.ApiVersion,
      Kind = entity.Kind,
      Name = entity.Metadata.Name,
      Uid = entity.Metadata.Uid,
      Controller = true,
      BlockOwnerDeletion = true,
    };
}
