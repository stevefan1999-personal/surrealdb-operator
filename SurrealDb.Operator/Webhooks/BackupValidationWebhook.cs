using System.Net;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using KubeOps.Operator.Web.Webhooks.Admission.Validation;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;

namespace SurrealDb.Operator.Webhooks;

[ValidationWebhook(typeof(Backup))]
public class BackupValidationWebhook(
  IKubernetesClient client,
  ILogger<BackupValidationWebhook> logger
) : ValidationWebhook<Backup>
{
  public override async Task<ValidationResult> CreateAsync(
    Backup entity, bool dryRun, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;

    if (!await IsCrdInstalledAsync<VeleroBackup>("velero", ct))
    {
      logger.LogWarning("Backup {Name}: denied — Velero not installed", entity.Metadata.Name);
      return Fail("Velero is not installed. Deploy Velero (velero.io CRDs) to enable backups.");
    }

    var destination = await client.GetAsync<BackupDestination>(
      entity.Spec.DestinationRef.Name, ns, ct);
    if (destination == null)
      return Fail($"BackupDestination '{entity.Spec.DestinationRef.Name}' not found.");
    if (!destination.Status.Ready)
      return Fail($"BackupDestination '{entity.Spec.DestinationRef.Name}' is not ready.");

    var cluster = await client.GetAsync<SurrealDbCluster>(
      entity.Spec.ClusterRef.Name, ns, ct);
    if (cluster == null)
      return Fail($"SurrealDbCluster '{entity.Spec.ClusterRef.Name}' not found.");

    if (cluster.Spec.Storage.Backend == StorageBackend.Memory)
      return Fail("Cannot backup memory backend.");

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

[ValidationWebhook(typeof(BackupSchedule))]
public class BackupScheduleValidationWebhook(
  IKubernetesClient client,
  ILogger<BackupScheduleValidationWebhook> logger
) : ValidationWebhook<BackupSchedule>
{
  public override async Task<ValidationResult> CreateAsync(
    BackupSchedule entity, bool dryRun, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;

    if (!await IsCrdInstalledAsync<VeleroSchedule>("velero", ct))
    {
      logger.LogWarning("BackupSchedule {Name}: denied — Velero not installed",
        entity.Metadata.Name);
      return Fail("Velero is not installed. Deploy Velero (velero.io CRDs) to enable backup schedules.");
    }

    var destination = await client.GetAsync<BackupDestination>(
      entity.Spec.DestinationRef.Name, ns, ct);
    if (destination == null)
      return Fail($"BackupDestination '{entity.Spec.DestinationRef.Name}' not found.");
    if (!destination.Status.Ready)
      return Fail($"BackupDestination '{entity.Spec.DestinationRef.Name}' is not ready.");

    var cluster = await client.GetAsync<SurrealDbCluster>(
      entity.Spec.ClusterRef.Name, ns, ct);
    if (cluster == null)
      return Fail($"SurrealDbCluster '{entity.Spec.ClusterRef.Name}' not found.");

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
