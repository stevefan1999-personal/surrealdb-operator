using System.Text.Json.Serialization;
using Newtonsoft.Json;
using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd;

[KubernetesEntity(Group = "surrealdb.io", ApiVersion = "v1alpha1", Kind = "Backup")]
[EntityScope(EntityScope.Namespaced)]
public partial class Backup : CustomKubernetesEntity<Backup.BackupSpec, Backup.BackupStatus>
{
  public class BackupSpec
  {
    /// <summary>Reference to the SurrealDbCluster to back up.</summary>
    public ResourceRef ClusterRef { get; set; } = new();

    /// <summary>Reference to the BackupDestination that defines the target repository.</summary>
    public ResourceRef DestinationRef { get; set; } = new();

    /// <summary>Reference to the BackupSchedule that created this backup.
    /// Null for manually-created backups.</summary>
    public ResourceRef? ScheduleRef { get; set; }

    /// <summary>When this backup expires. Null means keep until manually deleted.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>Retention policy: soft (subject to GFS algorithm) or hard (kept until expiresAt).</summary>
    public RetentionPolicy RetentionPolicy { get; set; } = RetentionPolicy.Soft;
  }

  public class ResourceRef
  {
    /// <summary>Name of the referenced resource in the same namespace.</summary>
    public string Name { get; set; } = "";
  }

  public class BackupStatus
  {
    /// <summary>When the backup operation started (ISO 8601).</summary>
    [JsonPropertyName("startedAt")]
    public DateTime? StartedAt { get; set; }

    /// <summary>When the backup operation completed (ISO 8601).</summary>
    [JsonPropertyName("completedAt")]
    public DateTime? CompletedAt { get; set; }

    /// <summary>Size of the backup data at the destination in bytes.</summary>
    [JsonPropertyName("sizeBytes")]
    public long? SizeBytes { get; set; }

    /// <summary>Name of the Velero Backup CR in the velero namespace that this
    /// surrealdb.io/Backup maps to (e.g. "clusterX-bak-1-abc12345").</summary>
    [JsonPropertyName("snapshotId")]
    public string? SnapshotId { get; set; }

    /// <summary>Human-readable message describing the current phase or last error.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    /// <summary>Name of the owned Velero Backup CR (velero namespace).
    /// Same value as snapshotId; explicit field for clarity.</summary>
    [JsonPropertyName("veleroBackupName")]
    [JsonProperty("veleroBackupName")]
    public string? VeleroBackupName { get; set; }

    /// <summary>Pass-through of Velero Backup phase:
    /// New, InProgress, Completed, Failed, PartiallyFailed, Deleting.</summary>
    [JsonPropertyName("veleroPhase")]
    [JsonProperty("veleroPhase")]
    public string? VeleroPhase { get; set; }

    /// <summary>Total non-fatal warnings surfaced from Velero Backup status.</summary>
    [JsonPropertyName("warnings")]
    [JsonProperty("warnings")]
    public int? Warnings { get; set; }

    /// <summary>Total fatal errors surfaced from Velero Backup status.</summary>
    [JsonPropertyName("errors")]
    [JsonProperty("errors")]
    public int? Errors { get; set; }

    /// <summary>Number of items backed up so far (from Velero progress).</summary>
    [JsonPropertyName("itemsBackedUp")]
    [JsonProperty("itemsBackedUp")]
    public int? ItemsBackedUp { get; set; }

    /// <summary>Total items to back up (from Velero progress).</summary>
    [JsonPropertyName("totalItems")]
    [JsonProperty("totalItems")]
    public int? TotalItems { get; set; }

    /// <summary>
    /// Standard Kubernetes status conditions for this backup.
    /// Expected condition types are defined in <see cref="ConditionType"/>.
    /// </summary>
    [JsonPropertyName("conditions")]
    [JsonProperty("conditions")]
    public List<V1Condition>? Conditions { get; set; }
  }

  /// <summary>
  /// Well-known condition type strings written to <see cref="BackupStatus.Conditions"/>.
  /// Use these constants in the controller to avoid magic strings.
  /// </summary>
  public static class ConditionType
  {
    /// <summary>Velero Backup is actively in progress (phase New or InProgress).</summary>
    public const string Synchronizing = "Synchronizing";

    /// <summary>Backup finished successfully and data is stored in the repository.</summary>
    public const string Complete = "Complete";

    /// <summary>Backup failed; see Reason/Message for details.</summary>
    public const string Failed = "Failed";

    /// <summary>Backup has expired per the retention policy and is pending deletion.</summary>
    public const string Expired = "Expired";

    /// <summary>
    /// Backup data has been actively verified to exist in the repository.
    /// True = Velero Backup CR exists with phase=Completed; False = missing or incomplete.
    /// </summary>
    public const string DataVerified = "DataVerified";
  }
}
