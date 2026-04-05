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
/// Reconciles the TidbCluster CR that backs a SurrealDbCluster when storage.backend == tikv.
/// Creates or updates the TidbCluster, reads its status, and propagates readiness into
/// the SurrealDbCluster status conditions.
/// </summary>
public static class TikvReconciler
{
  private static readonly TimeSpan WaitingRequeue = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan HealthyRequeue = TimeSpan.FromMinutes(5);

  /// <summary>Returns the TidbCluster name for the given SurrealDbCluster name.</summary>
  public static string GetTidbClusterName(string clusterName) => $"{clusterName}-tikv";

  /// <summary>
  /// Reconciles the TidbCluster CR for the given SurrealDbCluster.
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
    var tidbName = GetTidbClusterName(name);
    var tikvSpec = cluster.Spec.Storage.Tikv ?? new SurrealDbCluster.TikvSpec();
    var desired = BuildTidbCluster(tidbName, ns, tikvSpec, cluster);

    try
    {
      var existing = await client.GetAsync<TidbCluster>(tidbName, ns, ct);
      if (existing == null)
      {
        await client.CreateAsync(desired, ct);
        logger.LogInformation("Created TidbCluster {Namespace}/{Name}", ns, tidbName);
      }
      else if (SpecChanged(existing.Spec, desired.Spec))
      {
        existing.Spec = desired.Spec;
        await client.UpdateAsync(existing, ct);
        logger.LogInformation("Updated TidbCluster {Namespace}/{Name} spec", ns, tidbName);
      }
    }
    catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
    {
      // TiDB Operator CRDs are not installed in the cluster.
      logger.LogWarning(
        "TiDB Operator is not installed: cannot manage TidbCluster {Namespace}/{Name}. " +
        "Install tidb-operator to use storage.backend=tikv.",
        ns, tidbName);
      SetCondition(cluster, "TiKVReady", "False", "TiDBOperatorNotFound",
        "TiDB Operator CRDs are not installed. Deploy tidb-operator before using storage.backend=tikv.");
      cluster.Status.Tikv = null;
      return new TikvReconciliationResult(false, WaitingRequeue);
    }

    var current = await client.GetAsync<TidbCluster>(tidbName, ns, ct);
    return BuildResult(cluster, current, tikvSpec);
  }

  private static TidbCluster BuildTidbCluster(
    string name, string? ns, SurrealDbCluster.TikvSpec tikv, SurrealDbCluster owner)
  {
    return new TidbCluster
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
      Spec = new TidbCluster.TidbClusterSpec
      {
        Version = tikv.Version,
        Pd = new TidbCluster.PdSpec
        {
          Replicas = tikv.PdReplicas,
          StorageClassName = tikv.PdStorage.StorageClassName,
          Requests = new TidbCluster.StorageRequestSpec { Storage = tikv.PdStorage.Size },
        },
        Tikv = new TidbCluster.TikvSpec
        {
          Replicas = tikv.TikvReplicas,
          StorageClassName = tikv.TikvStorage.StorageClassName,
          Requests = new TidbCluster.StorageRequestSpec { Storage = tikv.TikvStorage.Size },
        },
      },
    };
  }

  private static bool SpecChanged(
    TidbCluster.TidbClusterSpec existing, TidbCluster.TidbClusterSpec desired)
  {
    var pdChanged = existing.Pd?.Replicas != desired.Pd?.Replicas
      || existing.Pd?.StorageClassName != desired.Pd?.StorageClassName;
    var tikvChanged = existing.Tikv?.Replicas != desired.Tikv?.Replicas
      || existing.Tikv?.StorageClassName != desired.Tikv?.StorageClassName;
    return pdChanged || tikvChanged;
  }

  private static TikvReconciliationResult BuildResult(
    SurrealDbCluster cluster, TidbCluster? current, SurrealDbCluster.TikvSpec tikvSpec)
  {
    if (current == null)
    {
      cluster.Status.Tikv = new SurrealDbCluster.TikvStatus();
      SetCondition(cluster, "TiKVReady", "False", "TiKVNotReady",
        "TiKV cluster is being provisioned");
      return new TikvReconciliationResult(false, WaitingRequeue);
    }

    // TiDB Operator exposes a single Ready bool in the stub.
    // Both PD and TiKV are considered ready when the cluster is Ready.
    var isReady = current.Status?.Ready ?? false;
    cluster.Status.Tikv = new SurrealDbCluster.TikvStatus
    {
      PdReady = isReady,
      TikvReady = isReady,
      PdReplicas = isReady ? (current.Spec?.Pd?.Replicas ?? tikvSpec.PdReplicas) : 0,
      TikvReplicas = isReady ? (current.Spec?.Tikv?.Replicas ?? tikvSpec.TikvReplicas) : 0,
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
