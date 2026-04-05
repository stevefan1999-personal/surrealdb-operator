using System.Net;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using KubeOps.Operator.Web.Webhooks.Admission.Validation;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;

namespace SurrealDb.Operator.Webhooks;

[ValidationWebhook(typeof(SurrealDbCluster))]
public class SurrealDbClusterValidationWebhook(
  IKubernetesClient client,
  ILogger<SurrealDbClusterValidationWebhook> logger
) : ValidationWebhook<SurrealDbCluster>
{
  public override async Task<ValidationResult> CreateAsync(
    SurrealDbCluster entity, bool dryRun, CancellationToken ct)
    => await ValidateAsync(entity, ct);

  public override async Task<ValidationResult> UpdateAsync(
    SurrealDbCluster oldEntity, SurrealDbCluster newEntity, bool dryRun, CancellationToken ct)
    => await ValidateAsync(newEntity, ct);

  private async Task<ValidationResult> ValidateAsync(SurrealDbCluster entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;

    if (entity.Spec.Storage.Backend == StorageBackend.TiKV)
    {
      if (!await IsCrdInstalledAsync<TikvCluster>(ns, ct))
      {
        logger.LogWarning(
          "SurrealDbCluster {Name}: denied — TiDB Operator v2 not installed",
          entity.Metadata.Name);
        return Fail(
          "TiDB Operator v2 is not installed. " +
          "Install tidb-operator v2 before using storage.backend=tikv.");
      }
    }

    if (entity.Spec.Tls?.Enabled == true && entity.Spec.Tls.IssuerRef != null)
    {
      if (!await IsCrdInstalledAsync<Certificate>(ns, ct))
      {
        logger.LogWarning(
          "SurrealDbCluster {Name}: denied — cert-manager not installed",
          entity.Metadata.Name);
        return Fail(
          "cert-manager is not installed. " +
          "Install cert-manager before using spec.tls.issuerRef.");
      }
    }

    return Success();
  }

  // Probes whether a CRD's API group is registered. Returns false only when
  // GetAsync throws an HttpOperationException(404), which the KubeOps client
  // produces when the API endpoint (not just the object) is missing.
  private async Task<bool> IsCrdInstalledAsync<T>(string? ns, CancellationToken ct)
    where T : class, k8s.IKubernetesObject<V1ObjectMeta>
  {
    try
    {
      await client.GetAsync<T>("__probe__", ns, ct);
      return true; // null = object not found; CRD is installed
    }
    catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
    {
      return false;
    }
  }
}
