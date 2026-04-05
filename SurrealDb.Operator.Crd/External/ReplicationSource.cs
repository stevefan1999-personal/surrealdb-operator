using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub type for VolSync's ReplicationSource CR (volsync.backube/v1alpha1).
/// Only models the restic-based backup fields this operator creates and reads.
/// Full spec: https://volsync.readthedocs.io/en/stable/usage/restic/index.html
/// </summary>
[KubernetesEntity(Group = "volsync.backube", ApiVersion = "v1alpha1", Kind = "ReplicationSource")]
[EntityScope(EntityScope.Namespaced)]
public partial class ReplicationSource : CustomKubernetesEntity<ReplicationSource.ReplicationSourceSpec, ReplicationSource.ReplicationSourceStatus>
{
  public class ReplicationSourceSpec
  {
    /// <summary>Name of the PersistentVolumeClaim to replicate.</summary>
    public string? SourcePVC { get; set; }

    /// <summary>Schedule trigger for periodic replication.</summary>
    public TriggerSpec? Trigger { get; set; }

    /// <summary>Restic-based backup configuration.</summary>
    public ResticSpec? Restic { get; set; }
  }

  public class TriggerSpec
  {
    /// <summary>Cron schedule for replication (e.g. "0 */6 * * *").</summary>
    public string? Schedule { get; set; }
  }

  public class ResticSpec
  {
    /// <summary>Name of the Secret containing Restic repository config (RESTIC_REPOSITORY, etc.).</summary>
    public string? RepoSecretRef { get; set; }

    /// <summary>StorageClassName used for the Restic cache volume.</summary>
    public string? CacheStorageClassName { get; set; }

    /// <summary>How often (in days) to prune old snapshots.</summary>
    public int? PruneIntervalDays { get; set; }

    /// <summary>Snapshot retention policy.</summary>
    public ResticRetainSpec? Retain { get; set; }
  }

  public class ResticRetainSpec
  {
    public int? Hourly { get; set; }
    public int? Daily { get; set; }
    public int? Weekly { get; set; }
    public int? Monthly { get; set; }
    public int? Yearly { get; set; }
  }

  public class ReplicationSourceStatus
  {
    /// <summary>Timestamp of the last successful replication.</summary>
    public string? LastSyncTime { get; set; }

    /// <summary>Duration of the last replication run.</summary>
    public string? LastSyncDuration { get; set; }

    /// <summary>Scheduled time of the next replication.</summary>
    public string? NextSyncTime { get; set; }
  }
}
