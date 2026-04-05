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

    if (spec.Method == BackupMethod.Restic)
    {
      if (spec.Restic == null)
        return Fail("spec.restic is required when method is restic.");

      var repoRef = spec.Restic.RepositorySecretRef;
      if (repoRef == null || string.IsNullOrEmpty(repoRef.Name))
        return Fail("spec.restic.repositorySecretRef.name is required.");

      if (await client.GetAsync<V1Secret>(repoRef.Name, ns, ct) == null)
      {
        logger.LogWarning(
          "BackupDestination {Name}: denied — Secret '{Secret}' not found",
          entity.Metadata.Name, repoRef.Name);
        return Fail($"Secret '{repoRef.Name}' not found.");
      }

      var passRef = spec.Restic.PasswordSecretRef;
      if (passRef != null && !string.IsNullOrEmpty(passRef.Name))
      {
        if (await client.GetAsync<V1Secret>(passRef.Name, ns, ct) == null)
          return Fail($"Secret '{passRef.Name}' not found.");
      }

      return Success();
    }

    if (spec.Method == BackupMethod.Rclone)
    {
      if (spec.Rclone == null)
        return Fail("spec.rclone is required when method is rclone.");

      var configRef = spec.Rclone.RcloneConfigSecretRef;
      if (configRef == null || string.IsNullOrEmpty(configRef.Name))
        return Fail("spec.rclone.rcloneConfigSecretRef.name is required.");

      if (await client.GetAsync<V1Secret>(configRef.Name, ns, ct) == null)
      {
        logger.LogWarning(
          "BackupDestination {Name}: denied — Secret '{Secret}' not found",
          entity.Metadata.Name, configRef.Name);
        return Fail($"Secret '{configRef.Name}' not found.");
      }

      if (string.IsNullOrEmpty(spec.Rclone.DestinationPath))
        return Fail("spec.rclone.destinationPath is required.");

      return Success();
    }

    return Fail($"Unknown backup method: {spec.Method}.");
  }
}
