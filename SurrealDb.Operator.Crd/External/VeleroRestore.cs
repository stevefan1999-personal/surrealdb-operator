using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub for Velero's Restore CR (velero.io/v1).
/// Models only the fields this operator creates and reads; full schema:
/// https://velero.io/docs/v1.18/api-types/restore/
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "Restore")]
[EntityScope(EntityScope.Namespaced)]
public partial class VeleroRestore : CustomKubernetesEntity<VeleroRestore.VeleroRestoreSpec, VeleroRestore.VeleroRestoreStatus>
{
  public VeleroRestore()
  {
    ApiVersion = "velero.io/v1";
    Kind = "Restore";
  }

  public class VeleroRestoreSpec
  {
    /// <summary>Name of the Backup to restore from. Mutually exclusive with ScheduleName.</summary>
    public string? BackupName { get; set; }

    /// <summary>Name of the Schedule whose latest successful backup should be restored.</summary>
    public string? ScheduleName { get; set; }

    /// <summary>Namespaces to restore. Empty means all namespaces in the source backup.</summary>
    public List<string>? IncludedNamespaces { get; set; }

    /// <summary>Namespaces to exclude from the restore.</summary>
    public List<string>? ExcludedNamespaces { get; set; }

    /// <summary>Resource kinds to include in the restore.</summary>
    public List<string>? IncludedResources { get; set; }

    /// <summary>Resource kinds to exclude from the restore.</summary>
    public List<string>? ExcludedResources { get; set; }

    /// <summary>Label selector applied to backed-up resources during restore.</summary>
    public V1LabelSelector? LabelSelector { get; set; }

    /// <summary>OR-ed label selectors for finer filtering.</summary>
    public List<V1LabelSelector>? OrLabelSelectors { get; set; }

    /// <summary>If true, restore cluster-scoped resources alongside namespaced ones.</summary>
    public bool? IncludeClusterResources { get; set; }

    /// <summary>Mapping from source-namespace → target-namespace (rename on restore).</summary>
    public Dictionary<string, string>? NamespaceMapping { get; set; }

    /// <summary>If true, restore PVs (otherwise PVCs are recreated and re-bound).</summary>
    public bool? RestorePVs { get; set; }

    /// <summary>If true, preserve NodePort assignments on restored Services.</summary>
    public bool? PreserveNodePorts { get; set; }

    /// <summary>How to handle resources that already exist in the target.
    /// One of: none, update.</summary>
    public string? ExistingResourcePolicy { get; set; }
  }

  public class VeleroRestoreStatus
  {
    /// <summary>Current phase of the restore. See:
    /// https://velero.io/docs/v1.18/api-types/restore/#status</summary>
    public string? Phase { get; set; }

    /// <summary>Validation errors discovered before the restore ran.</summary>
    public List<string>? ValidationErrors { get; set; }

    /// <summary>When the restore actually started running.</summary>
    public DateTime? StartTimestamp { get; set; }

    /// <summary>When the restore finished (success or failure).</summary>
    public DateTime? CompletionTimestamp { get; set; }

    /// <summary>Total non-fatal warnings during restore.</summary>
    public int? Warnings { get; set; }

    /// <summary>Total fatal errors during restore.</summary>
    public int? Errors { get; set; }

    /// <summary>Human-readable reason for failure, if any.</summary>
    public string? FailureReason { get; set; }

    /// <summary>Items processed and total items, for progress display.</summary>
    public RestoreProgress? Progress { get; set; }
  }

  public class RestoreProgress
  {
    public int? TotalItems { get; set; }
    public int? ItemsRestored { get; set; }
  }

  /// <summary>Well-known Velero Restore phase strings.</summary>
  public static class Phases
  {
    public const string New = "New";
    public const string FailedValidation = "FailedValidation";
    public const string InProgress = "InProgress";
    public const string WaitingForPluginOperations = "WaitingForPluginOperations";
    public const string WaitingForPluginOperationsPartiallyFailed = "WaitingForPluginOperationsPartiallyFailed";
    public const string Completed = "Completed";
    public const string PartiallyFailed = "PartiallyFailed";
    public const string Failed = "Failed";
    public const string Finalizing = "Finalizing";
    public const string FinalizingPartiallyFailed = "FinalizingPartiallyFailed";
  }
}
