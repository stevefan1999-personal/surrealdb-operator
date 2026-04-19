using System.Net;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using KubeOps.Operator.Web.Webhooks.Admission.Validation;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;

namespace SurrealDb.Operator.Webhooks;

[ValidationWebhook(typeof(Restore))]
public class RestoreValidationWebhook(
  IKubernetesClient client,
  ILogger<RestoreValidationWebhook> logger
) : ValidationWebhook<Restore>
{
  public override async Task<ValidationResult> CreateAsync(
    Restore entity, bool dryRun, CancellationToken ct)
    => await ValidateAsync(entity, ct);

  public override async Task<ValidationResult> UpdateAsync(
    Restore oldEntity, Restore newEntity, bool dryRun, CancellationToken ct)
    => await ValidateAsync(newEntity, ct);

  private async Task<ValidationResult> ValidateAsync(Restore entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;

    // Verify Velero CRDs are installed.
    if (!await IsCrdInstalledAsync<VeleroRestore>("velero", ct))
    {
      logger.LogWarning("Restore {Name}: denied — Velero not installed", entity.Metadata.Name);
      return Fail("Velero is not installed. Deploy Velero (velero.io CRDs) to enable restores.");
    }

    if (string.IsNullOrEmpty(entity.Spec.BackupRef.Name))
      return Fail("spec.backupRef.name is required.");

    // Verify the referenced Backup exists and is Complete.
    var backup = await client.GetAsync<Backup>(entity.Spec.BackupRef.Name, ns, ct);
    if (backup == null)
      return Fail($"Backup '{entity.Spec.BackupRef.Name}' not found.");

    var isComplete = backup.Status.Conditions?.Any(c =>
      c.Type == Backup.ConditionType.Complete && c.Status == "True") == true;

    if (!isComplete)
    {
      logger.LogWarning("Restore {Name}: denied — Backup '{Backup}' does not have Complete=True condition",
        entity.Metadata.Name, entity.Spec.BackupRef.Name);
      return Fail($"Backup '{entity.Spec.BackupRef.Name}' is not yet Complete.");
    }

    if (string.IsNullOrEmpty(backup.Status.VeleroBackupName))
      return Fail($"Backup '{entity.Spec.BackupRef.Name}' has no Velero Backup name; cannot restore.");

    // Verify the BackupDestination BSL is Available.
    var destination = await client.GetAsync<BackupDestination>(backup.Spec.DestinationRef.Name, ns, ct);
    if (destination == null)
    {
      logger.LogWarning("Restore {Name}: BackupDestination '{Dest}' not found",
        entity.Metadata.Name, backup.Spec.DestinationRef.Name);
      return Fail($"BackupDestination '{backup.Spec.DestinationRef.Name}' not found.");
    }

    if (!destination.Status.Ready)
    {
      logger.LogWarning("Restore {Name}: BackupDestination '{Dest}' is not ready (BSL unavailable)",
        entity.Metadata.Name, backup.Spec.DestinationRef.Name);
      return Fail($"BackupDestination '{backup.Spec.DestinationRef.Name}' is not ready (BSL unavailable).");
    }

    return Success();
  }

  private async Task<bool> IsCrdInstalledAsync<T>(string? ns, CancellationToken ct)
    where T : class, k8s.IKubernetesObject<V1ObjectMeta>
  {
    try
    {
      await client.GetAsync<T>("__probe__", ns, ct);
      return true;
    }
    catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
    {
      return false;
    }
  }
}
