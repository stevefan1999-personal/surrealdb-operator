using System.Text.Json.Serialization;
using Newtonsoft.Json;
using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd;

[KubernetesEntity(Group = "surrealdb.io", ApiVersion = "v1alpha1", Kind = "Restore")]
[EntityScope(EntityScope.Namespaced)]
public partial class Restore : CustomKubernetesEntity<Restore.RestoreSpec, Restore.RestoreStatus>
{
  public class RestoreSpec
  {
    /// <summary>Reference to the surrealdb.io/Backup to restore from (required).</summary>
    public Backup.ResourceRef BackupRef { get; set; } = new();

    /// <summary>Target SurrealDbCluster to restore into. When absent the restore is
    /// performed in-place into the cluster recorded in the referenced Backup.</summary>
    public Backup.ResourceRef? TargetClusterRef { get; set; }

    /// <summary>Mapping from source namespace → target namespace (rename on restore).
    /// Passed verbatim to the Velero Restore spec.</summary>
    public Dictionary<string, string>? NamespaceMapping { get; set; }

    /// <summary>If true (default), PersistentVolumes are restored alongside the
    /// PersistentVolumeClaims. Set to false to let PVCs rebind to fresh PVs.</summary>
    public bool? RestorePVs { get; set; } = true;

    /// <summary>Resource kinds to explicitly include in the restore.
    /// Empty means include all resources that were backed up.</summary>
    public List<string>? IncludedResources { get; set; }

    /// <summary>Resource kinds to exclude from the restore.</summary>
    public List<string>? ExcludedResources { get; set; }
  }

  public class RestoreStatus
  {
    /// <summary>Pass-through of Velero Restore phase: New, InProgress,
    /// WaitingForPluginOperations, Completed, PartiallyFailed, Failed.</summary>
    [JsonPropertyName("veleroPhase")]
    [JsonProperty("veleroPhase")]
    public string? VeleroPhase { get; set; }

    /// <summary>Name of the owned Velero Restore CR in the velero namespace.</summary>
    [JsonPropertyName("veleroRestoreName")]
    [JsonProperty("veleroRestoreName")]
    public string? VeleroRestoreName { get; set; }

    /// <summary>When the restore operation started (ISO 8601).</summary>
    [JsonPropertyName("startedAt")]
    [JsonProperty("startedAt")]
    public DateTime? StartedAt { get; set; }

    /// <summary>When the restore operation completed (ISO 8601).</summary>
    [JsonPropertyName("completedAt")]
    [JsonProperty("completedAt")]
    public DateTime? CompletedAt { get; set; }

    /// <summary>Total non-fatal warnings surfaced from Velero Restore status.</summary>
    [JsonPropertyName("warnings")]
    [JsonProperty("warnings")]
    public int? Warnings { get; set; }

    /// <summary>Total fatal errors surfaced from Velero Restore status.</summary>
    [JsonPropertyName("errors")]
    [JsonProperty("errors")]
    public int? Errors { get; set; }

    /// <summary>Human-readable message describing the current state or last error.</summary>
    [JsonPropertyName("message")]
    [JsonProperty("message")]
    public string? Message { get; set; }

    /// <summary>
    /// Standard Kubernetes status conditions for this restore.
    /// Expected condition types are defined in <see cref="ConditionType"/>.
    /// </summary>
    [JsonPropertyName("conditions")]
    [JsonProperty("conditions")]
    public List<V1Condition>? Conditions { get; set; }
  }

  /// <summary>
  /// Well-known condition type strings written to <see cref="RestoreStatus.Conditions"/>.
  /// Use these constants in the controller to avoid magic strings.
  /// </summary>
  public static class ConditionType
  {
    /// <summary>Velero Restore is actively in progress (phase New or InProgress).</summary>
    public const string Restoring = "Restoring";

    /// <summary>Restore finished successfully; target cluster is ready to use.</summary>
    public const string Complete = "Complete";

    /// <summary>Restore failed; see Reason/Message for details.</summary>
    public const string Failed = "Failed";
  }
}
