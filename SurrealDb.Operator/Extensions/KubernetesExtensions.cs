using System.Security.Cryptography;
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
  public static string[] BuildSurrealDbArgs(SurrealDbCluster.SurrealDbClusterSpec spec, string clusterName)
  {
    var backendPath = spec.Storage.Backend switch
    {
      // TiDB Operator v2 names the PD internal service as {pdgroup-name}-pd (port 2379).
      // PDGroup is named "{clusterName}-tikv", so the PD service is "{clusterName}-tikv-pd".
      StorageBackend.TiKV => $"tikv://{TikvReconciler.GetPDGroupName(clusterName)}-pd:2379",
      StorageBackend.RocksDb => "rocksdb:///data/surrealdb",
      _ => "memory",
    };

    var args = new List<string> { "start", "--bind", $"0.0.0.0:{spec.Surrealdb.Port}", "--log", spec.Surrealdb.LogLevel, backendPath };

    if (spec.Surrealdb.Auth is { RootUsername: not null })
      args.AddRange(["--user", spec.Surrealdb.Auth.RootUsername]);

    if (spec.Tls?.Enabled == true)
      args.AddRange(["--web-crt", "/etc/surrealdb/tls/tls.crt", "--web-key", "/etc/surrealdb/tls/tls.key"]);

    return args.ToArray();
  }

  public static string GetDeploymentName(string clusterName) => $"{clusterName}-surrealdb";
  public static string GetServiceName(string clusterName) => $"{clusterName}-surrealdb";
  public static string GetHeadlessServiceName(string clusterName) => $"{clusterName}-surrealdb-headless";
  public static string GetConfigMapName(string clusterName) => $"{clusterName}-surrealdb-config";
  public static string GetServiceAccountName(string clusterName, SurrealDbCluster.ServiceAccountSpec sa) =>
    string.IsNullOrEmpty(sa.Name) ? clusterName : sa.Name;
  public static string GetIngressName(string clusterName) => $"{clusterName}-surrealdb";
  public static string GetTlsSecretName(string clusterName, SurrealDbCluster.TlsSpec tls) =>
    tls.SecretName ?? $"{clusterName}-tls";
  public static string GetAuthSecretName(string clusterName) => $"{clusterName}-auth";

  /// <summary>Generates a cryptographically random alphanumeric password of the given length.</summary>
  public static string GenerateRandomPassword(int length)
  {
    const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    return RandomNumberGenerator.GetString(chars, length);
  }
}
