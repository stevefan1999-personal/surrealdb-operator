using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub for the TiDB Operator v2 PDGroup CR (core.pingcap.com/v1alpha1).
/// Manages a group of PD (Placement Driver) instances within a Cluster.
/// Validation: spec.template.spec.volumes must contain a volume named "data".
/// Full spec: https://docs.pingcap.com/tidb-in-kubernetes/v2.0/
/// </summary>
[KubernetesEntity(Group = "core.pingcap.com", ApiVersion = "v1alpha1", Kind = "PDGroup")]
[EntityScope(EntityScope.Namespaced)]
public partial class TikvPDGroup : CustomKubernetesEntity<TikvPDGroup.PDGroupSpec, TikvPDGroup.PDGroupStatus>
{
  public TikvPDGroup()
  {
    ApiVersion = "core.pingcap.com/v1alpha1";
    Kind = "PDGroup";
  }

  public class PDGroupSpec
  {
    /// <summary>Reference to the parent Cluster CR by name.</summary>
    public ClusterReference Cluster { get; set; } = new();

    /// <summary>Number of PD replicas. Should be an odd number (1, 3, 5).</summary>
    public int Replicas { get; set; } = 3;

    /// <summary>Pod template for PD instances.</summary>
    public PDGroupTemplate? Template { get; set; }
  }

  public class ClusterReference
  {
    /// <summary>Name of the Cluster CR in the same namespace. Immutable after creation.</summary>
    public string Name { get; set; } = "";
  }

  public class PDGroupTemplate
  {
    public PDGroupTemplateSpec? Spec { get; set; }
  }

  public class PDGroupTemplateSpec
  {
    /// <summary>TiDB cluster version (e.g. "v8.5.0"). Must be a semantic version.</summary>
    public string? Version { get; set; }

    /// <summary>
    /// Persistent volumes for PD. Must include a volume named "data" with mounts=[{type:"data"}].
    /// </summary>
    public List<VolumeSpec>? Volumes { get; set; }
  }

  public class VolumeSpec
  {
    /// <summary>Volume name. Must include "data" as required by TiDB Operator v2 validation.</summary>
    public string Name { get; set; } = "data";

    /// <summary>Storage size (e.g. "1Gi").</summary>
    public string? Storage { get; set; }

    /// <summary>StorageClass for the PVC. Null uses the cluster default.</summary>
    public string? StorageClassName { get; set; }

    /// <summary>Mount points for this volume. Required by v2 validation.</summary>
    public List<VolumeMountSpec> Mounts { get; set; } = [];
  }

  public class VolumeMountSpec
  {
    /// <summary>Mount type — use "data" for the primary PD data directory (/var/lib/pd).</summary>
    public string Type { get; set; } = "data";

    /// <summary>Mount path override. Null uses the component default.</summary>
    public string? MountPath { get; set; }
  }

  public class PDGroupStatus
  {
    /// <summary>Number of PD instances with a Ready condition.</summary>
    public int ReadyReplicas { get; set; }

    /// <summary>Total number of PD instances created by the controller.</summary>
    public int Replicas { get; set; }

    /// <summary>Standard Kubernetes status conditions.</summary>
    public List<V1Condition>? Conditions { get; set; }
  }
}
