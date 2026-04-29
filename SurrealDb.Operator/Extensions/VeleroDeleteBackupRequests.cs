using k8s.Models;
using SurrealDb.Operator.Crd.External;

namespace SurrealDb.Operator.Extensions;

public static class VeleroDeleteBackupRequests
{
  public const string Namespace = "velero";
  public const string Plural = "deletebackuprequests";

  public static VeleroDeleteBackupRequest Create(
    string requestName,
    string backupName,
    IDictionary<string, string>? extraLabels = null)
  {
    var labels = new Dictionary<string, string>
    {
      [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
    };

    if (extraLabels != null)
    {
      foreach (var (key, value) in extraLabels)
        labels[key] = value;
    }

    return new VeleroDeleteBackupRequest
    {
      Metadata = new V1ObjectMeta
      {
        Name = requestName,
        NamespaceProperty = Namespace,
        Labels = labels,
      },
      Spec = new VeleroDeleteBackupRequest.VeleroDeleteBackupRequestSpec
      {
        BackupName = backupName,
      },
    };
  }
}
