using System.Net;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;

namespace SurrealDb.Operator.Extensions;

/// <summary>
/// Reconciles VolSync ReplicationSource CRs that back up a SurrealDbCluster's data PVCs.
/// When backup.enabled is true, creates or updates one ReplicationSource per source PVC.
/// When backup.enabled is false, removes any existing ReplicationSources.
/// Sets the BackupHealthy status condition; propagates last-backup metadata into status.
/// </summary>
public static class BackupReconciler
{
  private const string BackupConditionType = "BackupHealthy";

  /// <summary>
  /// Reconciles VolSync ReplicationSources for the given cluster.
  /// Mutates cluster.Status.Backup and cluster.Status.Conditions in place;
  /// the caller is responsible for calling UpdateStatusAsync afterward.
  /// </summary>
  public static async Task ReconcileBackupAsync(
    IKubernetesClient client,
    SurrealDbCluster cluster,
    ILogger logger,
    CancellationToken ct)
  {
    var ns = cluster.Metadata.NamespaceProperty;
    var clusterName = cluster.Metadata.Name;

    if (cluster.Spec.Backup is not { Enabled: true } backup)
    {
      await CleanupReplicationSourcesAsync(client, cluster, ns, logger, ct);
      return;
    }

    foreach (var pvcName in SourcePvcNames(cluster))
    {
      var rsName = $"{clusterName}-backup-{pvcName}";
      await ReconcileReplicationSourceAsync(client, cluster, backup, pvcName, rsName, ns, logger, ct);
    }

    await SyncBackupStatusAsync(client, cluster, clusterName, ns, logger, ct);
  }

  // Returns the names of PVCs to back up, based on storage backend.
  // TiKV: each TiKV data PVC (one per replica); RocksDb: single data PVC; Memory: none.
  private static IEnumerable<string> SourcePvcNames(SurrealDbCluster cluster)
    => cluster.Spec.Storage.Backend switch
    {
      StorageBackend.TiKV => TikvPvcNames(cluster),
      StorageBackend.RocksDb => [$"{cluster.Metadata.Name}-data"],
      _ => [],
    };

  // TiDB Operator creates TiKV data PVCs as:
  //   storage-{tidbClusterName}-tikv-{ordinal}
  // where tidbClusterName = TikvReconciler.GetTidbClusterName(clusterName)
  private static IEnumerable<string> TikvPvcNames(SurrealDbCluster cluster)
  {
    var tidbClusterName = TikvReconciler.GetTidbClusterName(cluster.Metadata.Name);
    var replicas = cluster.Spec.Storage.Tikv?.TikvReplicas ?? 3;
    return Enumerable.Range(0, replicas)
      .Select(i => $"storage-{tidbClusterName}-tikv-{i}");
  }

  private static async Task ReconcileReplicationSourceAsync(
    IKubernetesClient client,
    SurrealDbCluster cluster,
    SurrealDbCluster.BackupSpec backup,
    string sourcePvc,
    string rsName,
    string ns,
    ILogger logger,
    CancellationToken ct)
  {
    var desired = BuildReplicationSource(cluster, backup, sourcePvc, rsName, ns);

    try
    {
      var existing = await client.GetAsync<ReplicationSource>(rsName, ns, ct);
      if (existing == null)
      {
        await client.CreateAsync(desired, ct);
        logger.LogInformation(
          "Created ReplicationSource {Namespace}/{Name} for cluster {Cluster}",
          ns, rsName, cluster.Metadata.Name);
      }
      else
      {
        existing.Spec = desired.Spec;
        await client.UpdateAsync(existing, ct);
        logger.LogDebug("Updated ReplicationSource {Namespace}/{Name}", ns, rsName);
      }

      SetCondition(cluster, BackupConditionType, "True", "BackupConfigured",
        "VolSync ReplicationSource reconciled successfully");
    }
    catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogWarning(
        "VolSync is not installed — cannot manage ReplicationSource {Namespace}/{Name}. " +
        "Install VolSync to enable automated backups.",
        ns, rsName);
      SetCondition(cluster, BackupConditionType, "False", "VolSyncNotInstalled",
        "VolSync CRDs are not installed. Deploy VolSync before enabling spec.backup.");
    }
  }

  private static ReplicationSource BuildReplicationSource(
    SurrealDbCluster cluster,
    SurrealDbCluster.BackupSpec backup,
    string sourcePvc,
    string rsName,
    string ns)
    => new()
    {
      Metadata = new V1ObjectMeta
      {
        Name = rsName,
        NamespaceProperty = ns,
        Labels = new Dictionary<string, string>
        {
          [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
          [KubernetesExtensions.PartOfLabel] = cluster.Metadata.Name,
        },
        OwnerReferences = [KubernetesExtensions.CreateOwnerReference(cluster)],
      },
      Spec = new ReplicationSource.ReplicationSourceSpec
      {
        SourcePVC = sourcePvc,
        Trigger = new ReplicationSource.TriggerSpec { Schedule = backup.Schedule },
        Restic = new ReplicationSource.ResticSpec
        {
          RepoSecretRef = backup.RepositorySecretRef?.Name,
          PruneIntervalDays = backup.PruneIntervalDays,
          Retain = new ReplicationSource.ResticRetainSpec
          {
            Hourly = backup.Retain.Hourly,
            Daily = backup.Retain.Daily,
            Weekly = backup.Retain.Weekly,
            Monthly = backup.Retain.Monthly,
            Yearly = backup.Retain.Yearly,
          },
        },
      },
    };

  private static async Task CleanupReplicationSourcesAsync(
    IKubernetesClient client,
    SurrealDbCluster cluster,
    string ns,
    ILogger logger,
    CancellationToken ct)
  {
    try
    {
      var existing = await client.ListAsync<ReplicationSource>(
        ns,
        labelSelector: $"{KubernetesExtensions.PartOfLabel}={cluster.Metadata.Name}",
        cancellationToken: ct);
      foreach (var rs in existing)
      {
        await client.DeleteAsync(rs, ct);
        logger.LogInformation("Deleted ReplicationSource {Namespace}/{Name}", ns, rs.Metadata.Name);
      }
    }
    catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
    {
      // VolSync not installed — nothing to clean up
    }
  }

  private static async Task SyncBackupStatusAsync(
    IKubernetesClient client,
    SurrealDbCluster cluster,
    string clusterName,
    string ns,
    ILogger logger,
    CancellationToken ct)
  {
    try
    {
      var sources = await client.ListAsync<ReplicationSource>(
        ns,
        labelSelector: $"{KubernetesExtensions.PartOfLabel}={clusterName}",
        cancellationToken: ct);

      // Find the most recently completed backup across all ReplicationSources.
      var latest = sources
        .Where(rs => rs.Status?.LastSyncTime != null)
        .OrderByDescending(rs => rs.Status!.LastSyncTime)
        .FirstOrDefault();

      cluster.Status.Backup ??= new SurrealDbCluster.BackupStatus();
      if (latest != null)
      {
        cluster.Status.Backup.LastBackupTime = latest.Status!.LastSyncTime;
        cluster.Status.Backup.LastBackupStatus = "Succeeded";
      }
    }
    catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("VolSync not installed — skipping backup status sync");
    }
  }

  private static void SetCondition(
    SurrealDbCluster cluster,
    string type,
    string status,
    string reason,
    string message)
  {
    cluster.Status.Conditions ??= [];
    var idx = cluster.Status.Conditions.FindIndex(c => c.Type == type);
    var condition = new V1Condition
    {
      Type = type,
      Status = status,
      Reason = reason,
      Message = message,
      LastTransitionTime = DateTime.UtcNow,
    };
    if (idx >= 0)
      cluster.Status.Conditions[idx] = condition;
    else
      cluster.Status.Conditions.Add(condition);
  }
}
