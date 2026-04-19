using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub for Velero's BackupStorageLocation CR (velero.io/v1).
/// Defines where backup tarballs are uploaded (S3 / GCS / Azure / S3-compatible).
/// Full schema: https://velero.io/docs/v1.18/api-types/backupstoragelocation/
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "BackupStorageLocation")]
[EntityScope(EntityScope.Namespaced)]
public partial class BackupStorageLocation : CustomKubernetesEntity<BackupStorageLocation.BackupStorageLocationSpec, BackupStorageLocation.BackupStorageLocationStatus>
{
  public BackupStorageLocation()
  {
    ApiVersion = "velero.io/v1";
    Kind = "BackupStorageLocation";
  }

  public class BackupStorageLocationSpec
  {
    /// <summary>Plugin provider name (e.g. "aws", "gcp", "azure").</summary>
    public string Provider { get; set; } = "";

    /// <summary>Object storage configuration (bucket + optional prefix).</summary>
    public ObjectStorageLocation? ObjectStorage { get; set; }

    /// <summary>Provider-specific config keys (region, s3Url, s3ForcePathStyle, etc.).</summary>
    public Dictionary<string, string>? Config { get; set; }

    /// <summary>If true, this BSL is used when Backups don't specify one explicitly.</summary>
    public bool? Default { get; set; }

    /// <summary>How often to validate the BSL (Format: 1m0s). Empty = use server default.</summary>
    public string? ValidationFrequency { get; set; }

    /// <summary>How often to sync the cluster's view with the storage backend.</summary>
    public string? BackupSyncPeriod { get; set; }

    /// <summary>Access mode: ReadWrite (default) or ReadOnly.</summary>
    public string? AccessMode { get; set; }

    /// <summary>Per-BSL credential override (Secret reference). When unset, the
    /// global cloud-credentials Secret in the velero namespace is used.</summary>
    public CredentialRef? Credential { get; set; }
  }

  public class ObjectStorageLocation
  {
    /// <summary>Bucket name in the object store.</summary>
    public string Bucket { get; set; } = "";

    /// <summary>Optional key prefix (e.g. "velero" creates s3://bucket/velero/...).</summary>
    public string? Prefix { get; set; }

    /// <summary>CA cert bundle (base64) for self-signed S3 endpoints.</summary>
    public string? CaCert { get; set; }
  }

  public class CredentialRef
  {
    /// <summary>Name of the Secret in the same namespace containing credentials.</summary>
    public string Name { get; set; } = "";

    /// <summary>Key inside the Secret holding the credentials file (INI format).</summary>
    public string Key { get; set; } = "";
  }

  public class BackupStorageLocationStatus
  {
    /// <summary>Current phase: Available or Unavailable.</summary>
    public string? Phase { get; set; }

    /// <summary>Last time Velero validated the BSL by listing the bucket.</summary>
    public DateTime? LastValidationTime { get; set; }

    /// <summary>Last time the cluster's Backup CRs were synced from the BSL.</summary>
    public DateTime? LastSyncedTime { get; set; }

    /// <summary>Revision counter for sync (server-managed).</summary>
    public string? LastSyncedRevision { get; set; }

    /// <summary>Effective access mode after validation.</summary>
    public string? AccessMode { get; set; }

    /// <summary>Human-readable validation error message.</summary>
    public string? Message { get; set; }
  }

  public static class Phases
  {
    public const string Available = "Available";
    public const string Unavailable = "Unavailable";
  }
}
