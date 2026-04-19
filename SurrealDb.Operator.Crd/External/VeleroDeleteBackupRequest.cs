using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub for Velero's DeleteBackupRequest CR (velero.io/v1).
/// Submitting one triggers Velero to delete the specified backup's data from the BSL.
/// Full schema: https://velero.io/docs/v1.18/api-types/deletebackuprequest/
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "DeleteBackupRequest")]
[EntityScope(EntityScope.Namespaced)]
public partial class VeleroDeleteBackupRequest
  : CustomKubernetesEntity<VeleroDeleteBackupRequest.VeleroDeleteBackupRequestSpec,
                            VeleroDeleteBackupRequest.VeleroDeleteBackupRequestStatus>
{
  public VeleroDeleteBackupRequest()
  {
    ApiVersion = "velero.io/v1";
    Kind = "DeleteBackupRequest";
  }

  public class VeleroDeleteBackupRequestSpec
  {
    /// <summary>Name of the Velero Backup CR to delete.</summary>
    public string BackupName { get; set; } = "";
  }

  public class VeleroDeleteBackupRequestStatus
  {
    /// <summary>Current phase: New, InProgress, Processed.</summary>
    public string? Phase { get; set; }

    /// <summary>Errors encountered during deletion.</summary>
    public List<string>? Errors { get; set; }
  }

  public static class Phases
  {
    public const string New = "New";
    public const string InProgress = "InProgress";
    public const string Processed = "Processed";
  }
}
