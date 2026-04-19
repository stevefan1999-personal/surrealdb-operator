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
    /// <summary>Velero object-store provider name. Defaults to "aws" (works for all
    /// S3-compatible endpoints including JuiceFS).</summary>
    public string Provider { get; set; } = "aws";

    /// <summary>S3 bucket name (required). For JuiceFS this is the JuiceFS volume name,
    /// e.g. "myjfs".</summary>
    public string Bucket { get; set; } = "";

    /// <summary>Optional key prefix inside the bucket (e.g. "surrealdb/").
    /// Passed verbatim to the Velero BSL spec.</summary>
    public string? Prefix { get; set; }

    /// <summary>Provider-specific config map passed verbatim to the BSL spec.
    /// For JuiceFS: region, s3ForcePathStyle, s3Url.</summary>
    public Dictionary<string, string>? Config { get; set; }

    /// <summary>Secret reference (name + key) for AWS-style credentials file.
    /// The operator mirrors this Secret into the velero namespace.</summary>
    public CredentialRef CredentialSecretRef { get; set; } = new();

    /// <summary>How often the Velero server syncs the BSL view from the bucket.
    /// Format: Go duration string, e.g. "1m", "5m". Defaults to "1m".</summary>
    public string? BackupSyncPeriod { get; set; } = "1m";
  }

  /// <summary>Reference to a Secret key holding credentials.</summary>
  public class CredentialRef
  {
    /// <summary>Name of the Secret in the same namespace.</summary>
    public string Name { get; set; } = "";

    /// <summary>Key inside the Secret whose value is the credentials file.</summary>
    public string Key { get; set; } = "";
  }

  public class BackupDestinationStatus
  {
    /// <summary>True when the Velero BackupStorageLocation phase is Available.</summary>
    public bool Ready { get; set; }

    /// <summary>Timestamp of the last successful BSL validation (ISO 8601).</summary>
    public string? LastValidated { get; set; }

    /// <summary>Name of the owned Velero BackupStorageLocation in the velero namespace.</summary>
    [JsonPropertyName("bslName")]
    [JsonProperty("bslName")]
    public string? BslName { get; set; }

    /// <summary>Pass-through of the Velero BSL phase: Available or Unavailable.</summary>
    [JsonPropertyName("phase")]
    [JsonProperty("phase")]
    public string? Phase { get; set; }

    /// <summary>Standard Kubernetes status conditions.</summary>
    [JsonPropertyName("conditions")]
    [JsonProperty("conditions")]
    public List<V1Condition>? Conditions { get; set; }
  }
}
