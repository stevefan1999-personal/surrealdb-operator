using System.Text.Json.Serialization;
using Newtonsoft.Json;
using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd;

[KubernetesEntity(Group = "surrealdb.io", ApiVersion = "v1alpha1", Kind = "BackupDestination")]
[EntityScope(EntityScope.Namespaced)]
public partial class BackupDestination : CustomKubernetesEntity<BackupDestination.BackupDestinationSpec, BackupDestination.BackupDestinationStatus>
{
  public class BackupDestinationSpec
  {
    /// <summary>Backup method: restic (deduplicating backup) or rclone (multi-cloud sync).</summary>
    public BackupMethod Method { get; set; } = BackupMethod.Restic;

    /// <summary>Restic repository configuration. Required when method is restic.</summary>
    public ResticDestinationSpec? Restic { get; set; }

    /// <summary>Rclone configuration. Required when method is rclone.</summary>
    public RcloneDestinationSpec? Rclone { get; set; }
  }

  public class ResticDestinationSpec
  {
    /// <summary>Reference to a Secret containing RESTIC_REPOSITORY, RESTIC_PASSWORD, and
    /// cloud provider credentials (e.g. AWS_ACCESS_KEY_ID).</summary>
    public SecretRef? RepositorySecretRef { get; set; }

    /// <summary>Optional separate Secret for RESTIC_PASSWORD only.
    /// Takes precedence over the password in repositorySecretRef.</summary>
    public SecretRef? PasswordSecretRef { get; set; }

    /// <summary>How often (in days) to run restic forget --prune to reclaim space.</summary>
    public int PruneIntervalDays { get; set; } = 14;
  }

  public class RcloneDestinationSpec
  {
    /// <summary>Reference to a Secret containing an rclone.conf file.</summary>
    public SecretRef? RcloneConfigSecretRef { get; set; }

    /// <summary>Rclone destination path (e.g. "s3:mybucket/surrealdb-backups").</summary>
    public string DestinationPath { get; set; } = "";
  }

  public class SecretRef
  {
    /// <summary>Name of the Secret in the same namespace.</summary>
    public string Name { get; set; } = "";
  }

  public class BackupDestinationStatus
  {
    /// <summary>True when the repository was last successfully probed.</summary>
    public bool Ready { get; set; }

    /// <summary>Timestamp of the last successful repository validation (ISO 8601).</summary>
    public string? LastValidated { get; set; }

    /// <summary>Standard Kubernetes status conditions.</summary>
    [JsonPropertyName("conditions")]
    [JsonProperty("conditions")]
    public List<V1Condition>? Conditions { get; set; }
  }
}
