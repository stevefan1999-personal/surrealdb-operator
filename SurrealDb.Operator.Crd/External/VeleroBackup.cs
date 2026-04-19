using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub for Velero's Backup CR (velero.io/v1).
/// Models only the fields this operator creates and reads; full schema:
/// https://velero.io/docs/v1.18/api-types/backup/
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "Backup")]
[EntityScope(EntityScope.Namespaced)]
public partial class VeleroBackup : CustomKubernetesEntity<VeleroBackup.VeleroBackupSpec, VeleroBackup.VeleroBackupStatus>
{
  public VeleroBackup()
  {
    ApiVersion = "velero.io/v1";
    Kind = "Backup";
  }

  public class VeleroBackupSpec
  {
    /// <summary>Namespaces to back up. Empty means all namespaces.</summary>
    public List<string>? IncludedNamespaces { get; set; }

    /// <summary>Namespaces to exclude from the backup.</summary>
    public List<string>? ExcludedNamespaces { get; set; }

    /// <summary>Resource kinds to include (e.g. "deployments", "persistentvolumeclaims").</summary>
    public List<string>? IncludedResources { get; set; }

    /// <summary>Resource kinds to exclude.</summary>
    public List<string>? ExcludedResources { get; set; }

    /// <summary>Label selector to filter resources backed up.</summary>
    public V1LabelSelector? LabelSelector { get; set; }

    /// <summary>List of label selectors (OR-ed together) for finer filtering.</summary>
    public List<V1LabelSelector>? OrLabelSelectors { get; set; }

    /// <summary>Whether cluster-scoped resources are included.</summary>
    public bool? IncludeClusterResources { get; set; }

    /// <summary>If true, volumes are backed up via FSB (kopia/restic) by default.
    /// Per-pod opt-out via annotation backup.velero.io/backup-volumes-excludes.</summary>
    public bool? DefaultVolumesToFsBackup { get; set; }

    /// <summary>If true, take CSI/native snapshots of volumes (independent of FSB).</summary>
    public bool? SnapshotVolumes { get; set; }

    /// <summary>Time after creation before the backup is eligible for GC. Format: 720h0m0s.</summary>
    public string? Ttl { get; set; }

    /// <summary>Name of the BackupStorageLocation to upload to. Defaults to the cluster default BSL.</summary>
    public string? StorageLocation { get; set; }

    /// <summary>VolumeSnapshotLocations to use (cloud snapshot providers).</summary>
    public List<string>? VolumeSnapshotLocations { get; set; }

    /// <summary>Pre/post backup hooks (commands run inside selected pods).</summary>
    public BackupHooks? Hooks { get; set; }

    /// <summary>If true, push backup data to a configured DataMover (e.g. Kasten K10) after snapshotting.</summary>
    public bool? SnapshotMoveData { get; set; }

    /// <summary>Name of the DataMover plugin to use when SnapshotMoveData=true.</summary>
    public string? Datamover { get; set; }
  }

  public class BackupHooks
  {
    /// <summary>Per-resource hook rules to run before/after backing up matching pods.</summary>
    public List<BackupResourceHookSpec>? Resources { get; set; }
  }

  public class BackupResourceHookSpec
  {
    /// <summary>Name of the rule (for logging/debugging).</summary>
    public string Name { get; set; } = "";

    /// <summary>Namespaces this rule applies to. Empty means all backed-up namespaces.</summary>
    public List<string>? IncludedNamespaces { get; set; }

    /// <summary>Resource label selector (only pods are supported as targets).</summary>
    public V1LabelSelector? LabelSelector { get; set; }

    /// <summary>Hooks to run before backing up matched pods (e.g. quiesce DB).</summary>
    public List<BackupResourceHook>? Pre { get; set; }

    /// <summary>Hooks to run after backing up matched pods (e.g. unquiesce DB).</summary>
    public List<BackupResourceHook>? Post { get; set; }
  }

  public class BackupResourceHook
  {
    /// <summary>Exec hook configuration (the only supported hook type).</summary>
    public ExecHook? Exec { get; set; }
  }

  public class ExecHook
  {
    /// <summary>Container name to exec into. Defaults to first container if empty.</summary>
    public string? Container { get; set; }

    /// <summary>Command to execute inside the container.</summary>
    public List<string> Command { get; set; } = [];

    /// <summary>"Fail" to abort the backup or "Continue" to log and proceed.</summary>
    public string? OnError { get; set; }

    /// <summary>How long to wait for the hook to complete. Format: 30s, 5m.</summary>
    public string? Timeout { get; set; }
  }

  public class VeleroBackupStatus
  {
    /// <summary>Current phase of the backup. See:
    /// https://velero.io/docs/v1.18/api-types/backup/#status</summary>
    public string? Phase { get; set; }

    /// <summary>Validation errors discovered before the backup ran.</summary>
    public List<string>? ValidationErrors { get; set; }

    /// <summary>When the backup actually started running.</summary>
    public DateTime? StartTimestamp { get; set; }

    /// <summary>When the backup finished (success or failure).</summary>
    public DateTime? CompletionTimestamp { get; set; }

    /// <summary>Computed expiration timestamp (StartTimestamp + Ttl).</summary>
    public DateTime? Expiration { get; set; }

    /// <summary>Total non-fatal warnings during backup.</summary>
    public int? Warnings { get; set; }

    /// <summary>Total fatal errors during backup.</summary>
    public int? Errors { get; set; }

    /// <summary>Human-readable reason for failure, if any.</summary>
    public string? FailureReason { get; set; }

    /// <summary>Total volume snapshots attempted (CSI/native).</summary>
    public int? VolumeSnapshotsAttempted { get; set; }

    /// <summary>Total volume snapshots completed successfully.</summary>
    public int? VolumeSnapshotsCompleted { get; set; }

    /// <summary>Items processed and total items, for progress display.</summary>
    public BackupProgress? Progress { get; set; }
  }

  public class BackupProgress
  {
    public int? TotalItems { get; set; }
    public int? ItemsBackedUp { get; set; }
  }

  /// <summary>Well-known Velero Backup phase strings.</summary>
  public static class Phases
  {
    public const string New = "New";
    public const string Queued = "Queued";
    public const string ReadyToStart = "ReadyToStart";
    public const string FailedValidation = "FailedValidation";
    public const string InProgress = "InProgress";
    public const string WaitingForPluginOperations = "WaitingForPluginOperations";
    public const string WaitingForPluginOperationsPartiallyFailed = "WaitingForPluginOperationsPartiallyFailed";
    public const string Finalizing = "Finalizing";
    public const string FinalizingPartiallyFailed = "FinalizingPartiallyFailed";
    public const string Completed = "Completed";
    public const string PartiallyFailed = "PartiallyFailed";
    public const string Failed = "Failed";
    public const string Deleting = "Deleting";
  }
}
