using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub for the TiDB Operator v2 Cluster CR (core.pingcap.com/v1alpha1).
/// Acts as a lightweight grouping wrapper; PDGroup and TiKVGroup reference it by name.
/// Full spec: https://docs.pingcap.com/tidb-in-kubernetes/v2.0/
/// </summary>
[KubernetesEntity(Group = "core.pingcap.com", ApiVersion = "v1alpha1", Kind = "Cluster")]
[EntityScope(EntityScope.Namespaced)]
public partial class TikvCluster : CustomKubernetesEntity<TikvCluster.TikvClusterSpec, TikvCluster.TikvClusterStatus>
{
  public TikvCluster()
  {
    ApiVersion = "core.pingcap.com/v1alpha1";
    Kind = "Cluster";
  }

  /// <summary>Cluster spec is intentionally minimal — component config lives in PDGroup/TiKVGroup.</summary>
  public class TikvClusterSpec { }

  public class TikvClusterStatus
  {
    /// <summary>Cluster ID assigned by TiDB Operator.</summary>
    public string? Id { get; set; }

    /// <summary>PD endpoint URL (e.g. "http://tikv-auto-tikv-pd.ns:2379").</summary>
    public string? Pd { get; set; }

    /// <summary>Generation last observed by the controller.</summary>
    public long? ObservedGeneration { get; set; }

    /// <summary>Per-component status summary (Kind + Replicas).</summary>
    public List<ComponentStatus>? Components { get; set; }

    /// <summary>Standard Kubernetes status conditions (e.g. Available, Progressing, Suspended).</summary>
    public List<V1Condition>? Conditions { get; set; }
  }

  public class ComponentStatus
  {
    /// <summary>Component kind (e.g. "PDGroup", "TiKVGroup").</summary>
    public string Kind { get; set; } = "";

    /// <summary>Number of ready replicas for this component.</summary>
    public int Replicas { get; set; }
  }
}
