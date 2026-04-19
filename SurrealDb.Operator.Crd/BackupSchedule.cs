using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;
using Newtonsoft.Json;
using System.Text.Json.Serialization;

namespace SurrealDb.Operator.Crd;

[KubernetesEntity(Group = "surrealdb.io", ApiVersion = "v1alpha1", Kind = "BackupSchedule")]
[EntityScope(EntityScope.Namespaced)]
public partial class BackupSchedule : CustomKubernetesEntity<BackupSchedule.BackupScheduleSpec, BackupSchedule.BackupScheduleStatus>
{
  public class BackupScheduleSpec
  {
    /// <summary>Reference to the SurrealDbCluster to back up.</summary>
    public ResourceRef ClusterRef { get; set; } = new();

    /// <summary>Reference to the BackupDestination that defines the target repository.</summary>
    public ResourceRef DestinationRef { get; set; } = new();

    /// <summary>Cron expression defining when backups run (UTC). E.g. "0 2 * * *" for 02:00 daily.</summary>
    public string Schedule { get; set; } = "0 2 * * *";

    /// <summary>Grandfather-Father-Son retention policy. Determines which Backup CRs are kept.</summary>
    public RetainSpec Retain { get; set; } = new();

    /// <summary>Absolute maximum number of Active + Expired Backup CRs for this schedule.
    /// When exceeded, the oldest Expired backups are force-deleted immediately.</summary>
    public int HardRetentionLimit { get; set; } = 50;

    /// <summary>Template applied to each auto-created Backup CR.</summary>
    public BackupTemplateSpec? BackupTemplate { get; set; }
  }

  public class ResourceRef
  {
    /// <summary>Name of the referenced resource in the same namespace.</summary>
    public string Name { get; set; } = "";
  }

  public class RetainSpec
  {
    /// <summary>Always keep the N most recent backups regardless of age.</summary>
    public int? Last { get; set; }

    /// <summary>Keep one backup per hour for the last N hours.</summary>
    public int? Hourly { get; set; }

    /// <summary>Keep one backup per day for the last N days.</summary>
    public int? Daily { get; set; }

    /// <summary>Keep one backup per week for the last N weeks.</summary>
    public int? Weekly { get; set; }

    /// <summary>Keep one backup per month for the last N months.</summary>
    public int? Monthly { get; set; }

    /// <summary>Keep one backup per year for the last N years.</summary>
    public int? Yearly { get; set; }
  }

  public class BackupTemplateSpec
  {
    /// <summary>Spec fields applied to each auto-created Backup CR.</summary>
    public BackupSpecTemplate Spec { get; set; } = new();
  }

  public class BackupSpecTemplate
  {
    /// <summary>Retention policy applied to auto-created backups.</summary>
    public RetentionPolicy RetentionPolicy { get; set; } = RetentionPolicy.Soft;
  }

  public class BackupScheduleStatus
  {
    /// <summary>Timestamp of the last backup triggered by this schedule (ISO 8601).</summary>
    public string? LastBackupTime { get; set; }

    /// <summary>Timestamp of the next scheduled backup (ISO 8601).</summary>
    public string? NextBackupTime { get; set; }

    /// <summary>Count of Backup CRs in Active phase for this schedule.</summary>
    public int ActiveBackups { get; set; }

    /// <summary>Count of Backup CRs in Expired phase for this schedule.</summary>
    public int ExpiredBackups { get; set; }

    /// <summary>Name of the owned Velero Schedule CR in the velero namespace.</summary>
    [JsonPropertyName("veleroScheduleName")]
    [JsonProperty("veleroScheduleName")]
    public string? VeleroScheduleName { get; set; }

    /// <summary>Name of the most recent Velero Backup spawned by the owned Schedule.</summary>
    [JsonPropertyName("lastVeleroBackupName")]
    [JsonProperty("lastVeleroBackupName")]
    public string? LastVeleroBackupName { get; set; }

    /// <summary>Generation of this spec that was last applied to the Velero Schedule.
    /// Used to detect drift and trigger a Schedule update.</summary>
    [JsonPropertyName("observedScheduleVersion")]
    [JsonProperty("observedScheduleVersion")]
    public long? ObservedScheduleVersion { get; set; }

    /// <summary>Standard Kubernetes status conditions.</summary>
    [JsonPropertyName("conditions")]
    [JsonProperty("conditions")]
    public List<V1Condition>? Conditions { get; set; }
  }
}
