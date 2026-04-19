using k8s.Models;
using KubeOps.KubernetesClient;
using KubeOps.Operator.Web.Webhooks.Admission.Validation;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;

namespace SurrealDb.Operator.Webhooks;

[ValidationWebhook(typeof(BackupDestination))]
public class BackupDestinationValidationWebhook(
  IKubernetesClient client,
  ILogger<BackupDestinationValidationWebhook> logger
) : ValidationWebhook<BackupDestination>
{
  public override async Task<ValidationResult> CreateAsync(
    BackupDestination entity, bool dryRun, CancellationToken ct)
    => await ValidateAsync(entity, ct);

  public override async Task<ValidationResult> UpdateAsync(
    BackupDestination oldEntity, BackupDestination newEntity, bool dryRun, CancellationToken ct)
    => await ValidateAsync(newEntity, ct);

  private async Task<ValidationResult> ValidateAsync(BackupDestination entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var spec = entity.Spec;

    if (string.IsNullOrEmpty(spec.Provider))
      return Fail("spec.provider is required (e.g. \"aws\" for S3-compatible).");

    if (string.IsNullOrEmpty(spec.Bucket))
      return Fail("spec.bucket is required.");

    var credRef = spec.CredentialSecretRef;
    if (credRef == null || string.IsNullOrEmpty(credRef.Name) || string.IsNullOrEmpty(credRef.Key))
      return Fail("spec.credentialSecretRef with both name and key is required.");

    var secret = await client.GetAsync<V1Secret>(credRef.Name, ns, ct);
    if (secret == null)
    {
      logger.LogWarning(
        "BackupDestination {Name}: denied — Secret '{Secret}' not found",
        entity.Metadata.Name, credRef.Name);
      return Fail($"Secret '{credRef.Name}' not found in namespace '{ns}'.");
    }

    if (secret.Data == null || !secret.Data.ContainsKey(credRef.Key))
      return Fail($"Secret '{credRef.Name}' does not contain key '{credRef.Key}'.");

    return Success();
  }
}
