using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub for Velero's Schedule CR (velero.io/v1).
/// Cron-based wrapper that periodically creates Backup CRs.
/// Full schema: https://velero.io/docs/v1.18/api-types/schedule/
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "Schedule")]
[EntityScope(EntityScope.Namespaced)]
public partial class VeleroSchedule : CustomKubernetesEntity<VeleroSchedule.VeleroScheduleSpec, VeleroSchedule.VeleroScheduleStatus>
{
  public VeleroSchedule()
  {
    ApiVersion = "velero.io/v1";
    Kind = "Schedule";
  }

  public class VeleroScheduleSpec
  {
    /// <summary>Cron expression in standard cron syntax (e.g. "0 */6 * * *").</summary>
    public string Schedule { get; set; } = "";

    /// <summary>Backup spec template applied to each generated Backup.</summary>
    public VeleroBackup.VeleroBackupSpec Template { get; set; } = new();

    /// <summary>If true, no new backups are scheduled.</summary>
    public bool? Paused { get; set; }

    /// <summary>If true, skip the immediate first backup that would otherwise fire on creation.</summary>
    public bool? SkipImmediately { get; set; }

    /// <summary>If true, generated Backups carry an owner reference back to this Schedule.</summary>
    public bool? UseOwnerReferencesInBackup { get; set; }
  }

  public class VeleroScheduleStatus
  {
    /// <summary>Current phase of the schedule (New, Enabled, FailedValidation).</summary>
    public string? Phase { get; set; }

    /// <summary>Validation errors discovered when the schedule was admitted.</summary>
    public List<string>? ValidationErrors { get; set; }

    /// <summary>Timestamp of the last triggered backup.</summary>
    public DateTime? LastBackup { get; set; }

    /// <summary>Timestamp of the last skipped fire (e.g. when controller was paused).</summary>
    public DateTime? LastSkipped { get; set; }
  }

  public static class Phases
  {
    public const string New = "New";
    public const string Enabled = "Enabled";
    public const string FailedValidation = "FailedValidation";
  }
}
