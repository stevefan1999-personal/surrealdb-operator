using k8s.Models;
using SurrealDb.Operator.Crd;

namespace SurrealDb.Operator.Extensions;

public static class KubernetesExtensions
{
  public const string ManagedByLabel = "app.kubernetes.io/managed-by";
  public const string ManagedByValue = "surrealdb-operator";
  public const string AppLabel = "app.kubernetes.io/name";
  public const string InstanceLabel = "app.kubernetes.io/instance";
  public const string ComponentLabel = "app.kubernetes.io/component";
  public const string PartOfLabel = "app.kubernetes.io/part-of";

  public static Dictionary<string, string> GetCommonLabels(string clusterName, string? component = null)
  {
    var labels = new Dictionary<string, string>
    {
      [ManagedByLabel] = ManagedByValue,
      [AppLabel] = "surrealdb",
      [InstanceLabel] = clusterName,
      [PartOfLabel] = clusterName,
    };
    if (component != null)
      labels[ComponentLabel] = component;
    return labels;
  }

  public static V1OwnerReference CreateOwnerReference(SurrealDbCluster entity) =>
    new()
    {
      ApiVersion = entity.ApiVersion,
      Kind = entity.Kind,
      Name = entity.Metadata.Name,
      Uid = entity.Metadata.Uid,
      Controller = true,
      BlockOwnerDeletion = true,
    };

  /// <summary>Builds the SurrealDB start command arguments from the cluster spec.</summary>
  public static string[] BuildSurrealDbArgs(SurrealDbCluster.SurrealDbClusterSpec spec)
  {
    var backendPath = spec.Storage.Backend switch
    {
      StorageBackend.TiKV => $"tikv://{GetPdServiceName(spec)}:2379",
      StorageBackend.RocksDb => "rocksdb:///data/surrealdb",
      _ => "memory",
    };

    return ["start", "--bind", $"0.0.0.0:{spec.Surrealdb.Port}", "--log", spec.Surrealdb.LogLevel, backendPath];
  }

  /// <summary>Returns the headless PD service name for TiKV discovery.</summary>
  private static string GetPdServiceName(SurrealDbCluster.SurrealDbClusterSpec spec) =>
    // TiDB Operator names the PD service as: {tidbcluster-name}-pd
    // We name the TidbCluster the same as the SurrealDbCluster
    "tikv-cluster-pd";

  public static string GetDeploymentName(string clusterName) => $"{clusterName}-surrealdb";
  public static string GetServiceName(string clusterName) => $"{clusterName}-surrealdb";
  public static string GetHeadlessServiceName(string clusterName) => $"{clusterName}-surrealdb-headless";
  public static string GetConfigMapName(string clusterName) => $"{clusterName}-surrealdb-config";
  public static string GetServiceAccountName(string clusterName, SurrealDbCluster.ServiceAccountSpec sa) =>
    string.IsNullOrEmpty(sa.Name) ? clusterName : sa.Name;
  public static string GetIngressName(string clusterName) => $"{clusterName}-surrealdb";
}
