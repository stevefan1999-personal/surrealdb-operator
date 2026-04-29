using System.Net;
using k8s.Autorest;
using k8s.Models;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Finalizer;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Controllers;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Finalizers;

public class BackupDestinationFinalizer(
  IKubernetesClient client,
  IKubernetesCustomObjects customObjects,
  ILogger<BackupDestinationFinalizer> logger
) : IEntityFinalizer<BackupDestination>
{
  private const string VeleroNamespace = "velero";

  public async Task<ReconciliationResult<BackupDestination>> FinalizeAsync(
    BackupDestination entity, CancellationToken cancellationToken)
  {
    var ns = entity.Metadata.NamespaceProperty ?? "default";
    var name = entity.Metadata.Name;
    await DeleteBslAsync(BackupDestinationController.GetBslName(ns, name), cancellationToken);
    await DeleteMirroredSecretAsync(
      BackupDestinationController.GetMirroredSecretName(ns, name), cancellationToken);
    return ReconciliationResult<BackupDestination>.Success(entity);
  }

  private async Task DeleteBslAsync(string name, CancellationToken cancellationToken)
  {
    try
    {
      await customObjects.DeleteAsync(
        "velero.io", "v1", VeleroNamespace, "backupstoragelocations", name,
        cancellationToken);
      logger.LogInformation("Deleted BackupStorageLocation {Name} while finalizing BackupDestination", name);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("BackupStorageLocation {Name} already gone", name);
    }
  }

  private async Task DeleteMirroredSecretAsync(string name, CancellationToken cancellationToken)
  {
    try
    {
      var secret = await client.GetAsync<V1Secret>(name, VeleroNamespace, cancellationToken);
      if (secret == null)
        return;

      await client.DeleteAsync(secret, cancellationToken);
      logger.LogInformation("Deleted mirrored Secret {Name} while finalizing BackupDestination", name);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("Mirrored Secret {Name} already gone", name);
    }
  }
}
