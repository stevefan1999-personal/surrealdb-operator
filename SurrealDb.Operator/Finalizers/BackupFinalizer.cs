using System.Net;
using k8s.Autorest;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Finalizer;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Finalizers;

public class BackupFinalizer(
  IKubernetesCustomObjects customObjects,
  ILogger<BackupFinalizer> logger
) : IEntityFinalizer<Backup>
{
  public async Task<ReconciliationResult<Backup>> FinalizeAsync(
    Backup entity, CancellationToken cancellationToken)
  {
    var veleroBackupName = entity.Status.VeleroBackupName;
    if (string.IsNullOrEmpty(veleroBackupName))
      return ReconciliationResult<Backup>.Success(entity);

    var deleteRequestName = $"{veleroBackupName}-del";
    var deleteRequest = VeleroDeleteBackupRequests.Create(deleteRequestName, veleroBackupName);

    try
    {
      await customObjects.CreateAsync(
        deleteRequest,
        "velero.io", "v1", VeleroDeleteBackupRequests.Namespace, VeleroDeleteBackupRequests.Plural,
        cancellationToken);
      logger.LogInformation(
        "Created DeleteBackupRequest {Name} while finalizing Backup {Namespace}/{Backup}",
        deleteRequestName, entity.Metadata.NamespaceProperty, entity.Metadata.Name);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
    {
      logger.LogDebug("DeleteBackupRequest {Name} already exists", deleteRequestName);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("Velero DeleteBackupRequest CRD is not installed");
    }

    return ReconciliationResult<Backup>.Success(entity);
  }
}
