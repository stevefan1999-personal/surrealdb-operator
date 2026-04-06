using System.Net;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;

namespace SurrealDb.Operator.Extensions;

/// <summary>
/// Result returned by TikvReconciler indicating readiness and when to requeue.
/// </summary>
public sealed record TikvReconciliationResult(bool IsReady, TimeSpan RequeueAfter);

/// <summary>
/// Reconciles the three TiDB Operator v2 CRs that back a SurrealDbCluster when
/// storage.backend == tikv: Cluster + PDGroup + TiKVGroup (core.pingcap.com/v1alpha1).
///
/// All three resources share the same name ({clusterName}-tikv) and carry owner references
/// to the parent SurrealDbCluster for cascading delete.
/// </summary>
public static class TikvReconciler
{
  private static readonly TimeSpan WaitingRequeue = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan HealthyRequeue = TimeSpan.FromMinutes(5);

  /// <summary>Returns the Cluster CR name for the given SurrealDbCluster name.</summary>
  public static string GetClusterName(string clusterName) => $"{clusterName}-tikv";

  /// <summary>
  /// Returns the PDGroup CR name for the given SurrealDbCluster name.
  /// The PD internal service is named {GetPDGroupName(clusterName)}-pd on port 2379.
  /// </summary>
  public static string GetPDGroupName(string clusterName) => GetClusterName(clusterName);

  /// <summary>Returns the TiKVGroup CR name for the given SurrealDbCluster name.</summary>
  public static string GetTiKVGroupName(string clusterName) => GetClusterName(clusterName);

  /// <summary>Alias for GetClusterName — preserved for BackupController compatibility.</summary>
  public static string GetTidbClusterName(string clusterName) => GetClusterName(clusterName);

  /// <summary>
  /// Reconciles the three TiDB Operator v2 CRs for the given SurrealDbCluster.
  /// Creates or updates: Cluster (lightweight wrapper), PDGroup, and TiKVGroup.
  /// Mutates cluster.Status.Tikv and cluster.Status.Conditions in place;
  /// the caller is responsible for calling UpdateStatusAsync afterward.
  /// </summary>
  public static async Task<TikvReconciliationResult> ReconcileTikvClusterAsync(
    IKubernetesClient client,
    SurrealDbCluster cluster,
    ILogger logger,
    CancellationToken ct)
  {
    var ns = cluster.Metadata.NamespaceProperty;
    var name = cluster.Metadata.Name;
    var clusterCrName = GetClusterName(name);
    var pdGroupName = GetPDGroupName(name);
    var tikvGroupName = GetTiKVGroupName(name);
    var tikvSpec = cluster.Spec.Storage.Tikv ?? new SurrealDbCluster.TikvSpec();

    try
    {
      // 1. Cluster — lightweight wrapper grouping PDGroup + TiKVGroup.
      var existingCluster = await client.GetAsync<TikvCluster>(clusterCrName, ns, ct);
      if (existingCluster == null)
      {
        await client.CreateAsync(BuildCluster(clusterCrName, ns, cluster), ct);
        logger.LogInformation("Created TiKV Cluster {Namespace}/{Name}", ns, clusterCrName);
      }

      // 2. PDGroup — PD (Placement Driver) instances.
      var desiredPd = BuildPDGroup(pdGroupName, clusterCrName, ns, tikvSpec, cluster);
      var existingPd = await client.GetAsync<TikvPDGroup>(pdGroupName, ns, ct);
      if (existingPd == null)
      {
        await client.CreateAsync(desiredPd, ct);
        logger.LogInformation("Created PDGroup {Namespace}/{Name}", ns, pdGroupName);
      }
      else if (PDGroupSpecChanged(existingPd.Spec, desiredPd.Spec))
      {
        existingPd.Spec = desiredPd.Spec;
        await client.UpdateAsync(existingPd, ct);
        logger.LogInformation("Updated PDGroup {Namespace}/{Name} spec", ns, pdGroupName);
      }

      // 3. TiKVGroup — TiKV storage instances.
      var desiredTikv = BuildTiKVGroup(tikvGroupName, clusterCrName, ns, tikvSpec, cluster);
      var existingTikv = await client.GetAsync<TikvTiKVGroup>(tikvGroupName, ns, ct);
      if (existingTikv == null)
      {
        await client.CreateAsync(desiredTikv, ct);
        logger.LogInformation("Created TiKVGroup {Namespace}/{Name}", ns, tikvGroupName);
      }
      else if (TiKVGroupSpecChanged(existingTikv.Spec, desiredTikv.Spec))
      {
        existingTikv.Spec = desiredTikv.Spec;
        await client.UpdateAsync(existingTikv, ct);
        logger.LogInformation("Updated TiKVGroup {Namespace}/{Name} spec", ns, tikvGroupName);
      }
    }
    catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
    {
      // TiDB Operator v2 CRDs (core.pingcap.com) are not installed.
      logger.LogWarning(
        "TiDB Operator v2 is not installed: cannot manage TiKV resources {Namespace}/{Name}. " +
        "Install tidb-operator v2 to use storage.backend=tikv.",
        ns, clusterCrName);
      SetCondition(cluster, "TiKVReady", "False", "TiDBOperatorNotFound",
        "TiDB Operator v2 CRDs (core.pingcap.com) are not installed. " +
        "Deploy tidb-operator v2 before using storage.backend=tikv.");
      cluster.Status.Tikv = null;
      return new TikvReconciliationResult(false, WaitingRequeue);
    }

    var tikvClusterCr = await client.GetAsync<TikvCluster>(clusterCrName, ns, ct);
    var pdGroup = await client.GetAsync<TikvPDGroup>(pdGroupName, ns, ct);
    var tikvGroup = await client.GetAsync<TikvTiKVGroup>(tikvGroupName, ns, ct);
    return BuildResult(cluster, tikvClusterCr, pdGroup, tikvGroup, tikvSpec);
  }

  private static TikvCluster BuildCluster(string name, string? ns, SurrealDbCluster owner) =>
    new()
    {
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Labels = new Dictionary<string, string>
        {
          [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
          [KubernetesExtensions.PartOfLabel] = owner.Metadata.Name,
        },
        OwnerReferences = [KubernetesExtensions.CreateOwnerReference(owner)],
      },
      Spec = new TikvCluster.TikvClusterSpec(),
    };

  private static TikvPDGroup BuildPDGroup(
    string name, string clusterCrName, string? ns, SurrealDbCluster.TikvSpec tikv, SurrealDbCluster owner) =>
    new()
    {
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Labels = new Dictionary<string, string>
        {
          [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
          [KubernetesExtensions.PartOfLabel] = owner.Metadata.Name,
        },
        OwnerReferences = [KubernetesExtensions.CreateOwnerReference(owner)],
      },
      Spec = new TikvPDGroup.PDGroupSpec
      {
        Cluster = new TikvPDGroup.ClusterReference { Name = clusterCrName },
        Replicas = tikv.PdReplicas,
        Template = new TikvPDGroup.PDGroupTemplate
        {
          Spec = new TikvPDGroup.PDGroupTemplateSpec
          {
            Version = tikv.Version,
            Volumes =
            [
              new()
              {
                Name = "data",
                Storage = tikv.PdStorage.Size,
                StorageClassName = tikv.PdStorage.StorageClassName,
                Mounts = [new() { Type = "data" }],
              },
            ],
          },
        },
      },
    };

  private static TikvTiKVGroup BuildTiKVGroup(
    string name, string clusterCrName, string? ns, SurrealDbCluster.TikvSpec tikv, SurrealDbCluster owner) =>
    new()
    {
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Labels = new Dictionary<string, string>
        {
          [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
          [KubernetesExtensions.PartOfLabel] = owner.Metadata.Name,
        },
        OwnerReferences = [KubernetesExtensions.CreateOwnerReference(owner)],
      },
      Spec = new TikvTiKVGroup.TiKVGroupSpec
      {
        Cluster = new TikvTiKVGroup.ClusterReference { Name = clusterCrName },
        Replicas = tikv.TikvReplicas,
        Template = new TikvTiKVGroup.TiKVGroupTemplate
        {
          Spec = new TikvTiKVGroup.TiKVGroupTemplateSpec
          {
            Version = tikv.Version,
            Volumes =
            [
              new()
              {
                Name = "data",
                Storage = tikv.TikvStorage.Size,
                StorageClassName = tikv.TikvStorage.StorageClassName,
                Mounts = [new() { Type = "data" }],
              },
            ],
          },
        },
      },
    };

  private static bool PDGroupSpecChanged(
    TikvPDGroup.PDGroupSpec existing, TikvPDGroup.PDGroupSpec desired)
  {
    if (existing.Replicas != desired.Replicas) return true;
    var es = existing.Template?.Spec;
    var ds = desired.Template?.Spec;
    return es?.Version != ds?.Version
      || es?.Volumes?.FirstOrDefault()?.Storage != ds?.Volumes?.FirstOrDefault()?.Storage
      || es?.Volumes?.FirstOrDefault()?.StorageClassName != ds?.Volumes?.FirstOrDefault()?.StorageClassName;
  }

  private static bool TiKVGroupSpecChanged(
    TikvTiKVGroup.TiKVGroupSpec existing, TikvTiKVGroup.TiKVGroupSpec desired)
  {
    if (existing.Replicas != desired.Replicas) return true;
    var es = existing.Template?.Spec;
    var ds = desired.Template?.Spec;
    return es?.Version != ds?.Version
      || es?.Volumes?.FirstOrDefault()?.Storage != ds?.Volumes?.FirstOrDefault()?.Storage
      || es?.Volumes?.FirstOrDefault()?.StorageClassName != ds?.Volumes?.FirstOrDefault()?.StorageClassName;
  }

  private static TikvReconciliationResult BuildResult(
    SurrealDbCluster cluster,
    TikvCluster? tikvCluster,
    TikvPDGroup? pdGroup,
    TikvTiKVGroup? tikvGroup,
    SurrealDbCluster.TikvSpec tikvSpec)
  {
    if (pdGroup == null || tikvGroup == null)
    {
      cluster.Status.Tikv = new SurrealDbCluster.TikvStatus();
      SetCondition(cluster, "TiKVReady", "False", "TiKVNotReady",
        "TiKV resources are being provisioned");
      return new TikvReconciliationResult(false, WaitingRequeue);
    }

    var pdReady = pdGroup.Status?.ReadyReplicas >= tikvSpec.PdReplicas;
    var tikvReady = tikvGroup.Status?.ReadyReplicas >= tikvSpec.TikvReplicas;
    var isReady = pdReady && tikvReady;

    cluster.Status.Tikv = new SurrealDbCluster.TikvStatus
    {
      PdReady = pdReady,
      TikvReady = tikvReady,
      PdReplicas = pdGroup.Status?.ReadyReplicas ?? 0,
      TikvReplicas = tikvGroup.Status?.ReadyReplicas ?? 0,
      ClusterId = tikvCluster?.Status?.Id,
      PdEndpoint = tikvCluster?.Status?.Pd,
      ClusterConditions = tikvCluster?.Status?.Conditions,
    };

    if (!isReady)
    {
      SetCondition(cluster, "TiKVReady", "False", "TiKVNotReady",
        "TiKV cluster is not yet ready");
      return new TikvReconciliationResult(false, WaitingRequeue);
    }

    SetCondition(cluster, "TiKVReady", "True", "TiKVReady",
      "TiKV cluster is healthy and ready");
    return new TikvReconciliationResult(true, HealthyRequeue);
  }

  private static void SetCondition(
    SurrealDbCluster cluster, string type, string status, string reason, string message)
  {
    cluster.Status.Conditions ??= [];
    var idx = cluster.Status.Conditions.FindIndex(c => c.Type == type);
    var condition = new V1Condition
    {
      Type = type,
      Status = status,
      Reason = reason,
      Message = message,
      LastTransitionTime = DateTime.UtcNow,
    };
    if (idx >= 0)
      cluster.Status.Conditions[idx] = condition;
    else
      cluster.Status.Conditions.Add(condition);
  }
}
