using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub type for the TiDB Operator's TidbCluster CR (pingcap.com/v1alpha1).
/// Only models the PD and TiKV components — the fields this operator reads and writes.
/// Full spec: https://docs.pingcap.com/tidb-in-kubernetes/stable/tidb-cluster-configuration-guide
/// </summary>
[KubernetesEntity(Group = "pingcap.com", ApiVersion = "v1alpha1", Kind = "TidbCluster")]
[EntityScope(EntityScope.Namespaced)]
public partial class TidbCluster : CustomKubernetesEntity<TidbCluster.TidbClusterSpec, TidbCluster.TidbClusterStatus>
{
  public TidbCluster()
  {
    ApiVersion = "pingcap.com/v1alpha1";
    Kind = "TidbCluster";
  }

  public class TidbClusterSpec
  {
    /// <summary>TiDB cluster version (e.g. "v8.5.0"). Required by TiDB Operator.</summary>
    public string Version { get; set; } = "v8.5.0";

    /// <summary>PD (Placement Driver) component configuration.</summary>
    public PdSpec? Pd { get; set; }

    /// <summary>TiKV storage node configuration.</summary>
    public TikvSpec? Tikv { get; set; }
  }

  public class PdSpec
  {
    public int Replicas { get; set; } = 3;
    public string? StorageClassName { get; set; }
    public StorageRequestSpec? Requests { get; set; }
  }

  public class TikvSpec
  {
    public int Replicas { get; set; } = 3;
    public string? StorageClassName { get; set; }
    public StorageRequestSpec? Requests { get; set; }
  }

  /// <summary>Mirrors Kubernetes ResourceRequirements.requests for storage sizing.</summary>
  public class StorageRequestSpec
  {
    public string? Storage { get; set; }
  }

  public class TidbClusterStatus
  {
    /// <summary>True when all PD and TiKV members are healthy and ready.</summary>
    public bool Ready { get; set; }
  }
}
