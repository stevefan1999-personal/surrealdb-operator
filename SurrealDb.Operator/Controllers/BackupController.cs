using System.Net;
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
    var ns = entity.Metadata.NamespaceProperty;
    logger.LogInformation("Reconciling Backup {Namespace}/{Name}", ns, entity.Metadata.Name);

    // Terminal states — requeue slowly for periodic checks only.
    if (HasCondition(entity, Backup.ConditionType.Failed, "True"))
      return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
    if (HasCondition(entity, Backup.ConditionType.Expired, "True"))
      return ReconciliationResult<Backup>.Success(entity, NormalRequeue);

    if (HasCondition(entity, Backup.ConditionType.Complete, "True"))
      return await ReconcileActiveAsync(entity, ns, ct);
    if (HasCondition(entity, Backup.ConditionType.Synchronizing, "True"))
      return await ReconcileInProgressAsync(entity, ns, ct);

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
    entity.Status.StartedAt = DateTime.UtcNow;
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

    await client.UpdateStatusAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, ShortRequeue);
  }

  private async Task FreezeDeploymentAsync(SurrealDbCluster cluster, string? ns, CancellationToken ct)
  {
    var depName = KubernetesExtensions.GetDeploymentName(cluster.Metadata.Name);
    var deployment = await client.GetAsync<V1Deployment>(depName, ns, ct);
    // Skip if already at 0 (idempotent on retry) or if deployment not found.
    if (deployment is not { Spec.Replicas: > 0 })
      return;

    deployment.Spec.Replicas = 0;
    await client.UpdateAsync(deployment, ct);
    logger.LogInformation("Scaled Deployment {Name} to 0 for backup freeze", depName);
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
    var desired = BuildReplicationSource(entity, rsName, sourcePvc, destination, ns);
    var existing = await client.GetAsync<ReplicationSource>(rsName, ns, ct);
    if (existing == null)
    {
      await client.CreateAsync(desired, ct);
      logger.LogInformation("Created ReplicationSource {Namespace}/{Name}", ns, rsName);
    }
    else
    {
      // Skip update if trigger already matches — avoids 409 race with VolSync controller.
      if (existing.Spec.Trigger?.Manual == desired.Spec.Trigger?.Manual)
        return;
      // Re-fetch to get latest resourceVersion before update.
      var fresh = await client.GetAsync<ReplicationSource>(rsName, ns, ct);
      if (fresh == null) return;
      fresh.Spec = desired.Spec;
      await client.UpdateAsync(fresh, ct);
    }
  }

  private static ReplicationSource BuildReplicationSource(
    Backup entity, string rsName, string sourcePvc,
    BackupDestination destination, string? ns)
  {
    var spec = new ReplicationSource.ReplicationSourceSpec
    {
      SourcePVC = sourcePvc,
      // The backup's own name is the manual trigger token — unique within the namespace.
      Trigger = new ReplicationSource.TriggerSpec { Manual = entity.Metadata.Name },
    };

    if (destination.Spec.Method == BackupMethod.Restic && destination.Spec.Restic != null)
    {
      spec.Restic = new ReplicationSource.ResticSpec
      {
        Repository = destination.Spec.Restic.RepositorySecretRef?.Name,
        CopyMethod = "Direct",
        PruneIntervalDays = destination.Spec.Restic.PruneIntervalDays,
      };
    }
    else if (destination.Spec.Method == BackupMethod.Rclone && destination.Spec.Rclone != null)
    {
      spec.Rclone = new ReplicationSource.RcloneSpec
      {
        RcloneConfig = destination.Spec.Rclone.RcloneConfigSecretRef?.Name,
        RcloneDestPath = destination.Spec.Rclone.DestinationPath,
        CopyMethod = "Direct",
      };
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

    SetCondition(entity, Backup.ConditionType.Complete, "True", "BackupComplete",
      "Backup completed successfully");
    SetCondition(entity, Backup.ConditionType.Synchronizing, "False", "BackupComplete",
      "Backup completed successfully");
    entity.Status.CompletedAt = DateTime.UtcNow;
    entity.Status.Message = "Backup completed successfully";
    // Use the first RS name as a stable identifier (snapshotId is RS-specific for Restic).
    entity.Status.SnapshotId = sources[0].Metadata.Name;

    var clusterForUnfreeze = await client.GetAsync<SurrealDbCluster>(entity.Spec.ClusterRef.Name, ns, ct);
    if (clusterForUnfreeze != null)
      await UnfreezeDeploymentIfNeededAsync(clusterForUnfreeze, ns, ct);

    await client.UpdateStatusAsync(entity, ct);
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
      await client.UpdateStatusAsync(entity, ct);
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
      await client.UpdateStatusAsync(entity, ct);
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
      await client.UpdateStatusAsync(entity, ct);
      return;
    }

    var allVerified = sources.All(rs => rs.Status?.LastManualSync == entity.Metadata.Name);
    if (!allVerified)
    {
      SetCondition(entity, Backup.ConditionType.DataVerified, "False", "SnapshotNotFound",
        "One or more ReplicationSources do not have a valid sync record for this backup");
      await client.UpdateStatusAsync(entity, ct);
      return;
    }

    SetCondition(entity, Backup.ConditionType.DataVerified, "True", "SnapshotExists",
      "All ReplicationSources carry a valid sync record confirming data is present");
    await client.UpdateStatusAsync(entity, ct);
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
    await client.UpdateStatusAsync(entity, ct);
    return ReconciliationResult<Backup>.Success(entity, NormalRequeue);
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
