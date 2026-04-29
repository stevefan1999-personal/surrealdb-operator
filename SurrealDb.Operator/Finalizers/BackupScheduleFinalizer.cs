using System.Net;
using k8s.Autorest;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Finalizer;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Finalizers;

public class BackupScheduleFinalizer(
  IKubernetesCustomObjects customObjects,
  ILogger<BackupScheduleFinalizer> logger
) : IEntityFinalizer<BackupSchedule>
{
  private const string VeleroNamespace = "velero";

  public async Task<ReconciliationResult<BackupSchedule>> FinalizeAsync(
    BackupSchedule entity, CancellationToken cancellationToken)
  {
    if (string.IsNullOrEmpty(entity.Status.VeleroScheduleName))
      return ReconciliationResult<BackupSchedule>.Success(entity);

    try
    {
      await customObjects.DeleteAsync(
        "velero.io", "v1", VeleroNamespace, "schedules", entity.Status.VeleroScheduleName,
        cancellationToken);
      logger.LogInformation(
        "Deleted Velero Schedule {Name} while finalizing BackupSchedule {Namespace}/{Schedule}",
        entity.Status.VeleroScheduleName, entity.Metadata.NamespaceProperty, entity.Metadata.Name);
    }
    catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogDebug("Velero Schedule {Name} already gone", entity.Status.VeleroScheduleName);
    }

    return ReconciliationResult<BackupSchedule>.Success(entity);
  }
}
