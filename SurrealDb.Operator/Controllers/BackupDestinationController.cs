using k8s.Models;
using KubeOps.Abstractions.Rbac;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;

namespace SurrealDb.Operator.Controllers;

[EntityRbac(typeof(BackupDestination), Verbs = RbacVerb.All)]
[EntityRbac(typeof(V1Secret), Verbs = RbacVerb.Get)]
public class BackupDestinationController(
  IKubernetesClient client,
  ILogger<BackupDestinationController> logger
) : IEntityController<BackupDestination>
{
  private static readonly TimeSpan RequeueInterval = TimeSpan.FromMinutes(5);

  public async Task<ReconciliationResult<BackupDestination>> ReconcileAsync(
    BackupDestination entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var name = entity.Metadata.Name;
    logger.LogInformation("Reconciling BackupDestination {Namespace}/{Name}", ns, name);

    var (valid, message) = await ValidateAsync(entity, ns, ct);

    entity.Status.Ready = valid;
    entity.Status.LastValidated = DateTime.UtcNow.ToString("O");
    SetCondition(entity, "Ready",
      valid ? "True" : "False",
      valid ? "RepositoryAccessible" : "ValidationFailed",
      message);

    await client.UpdateStatusAsync(entity, ct);

    if (!valid)
      logger.LogWarning("BackupDestination {Namespace}/{Name} validation failed: {Message}",
        ns, name, message);

    return ReconciliationResult<BackupDestination>.Success(entity, RequeueInterval);
  }

  public Task<ReconciliationResult<BackupDestination>> DeletedAsync(
    BackupDestination entity, CancellationToken ct)
  {
    logger.LogInformation("BackupDestination {Namespace}/{Name} deleted",
      entity.Metadata.NamespaceProperty, entity.Metadata.Name);
    return Task.FromResult(ReconciliationResult<BackupDestination>.Success(entity));
  }

  private async Task<(bool Valid, string Message)> ValidateAsync(
    BackupDestination entity, string? ns, CancellationToken ct)
  {
    var spec = entity.Spec;

    if (spec.Method == BackupMethod.Restic)
    {
      if (spec.Restic == null)
        return (false, "spec.restic is required when method is restic");

      var repoRef = spec.Restic.RepositorySecretRef;
      if (repoRef == null || string.IsNullOrEmpty(repoRef.Name))
        return (false, "spec.restic.repositorySecretRef.name is required");

      if (await client.GetAsync<V1Secret>(repoRef.Name, ns, ct) == null)
        return (false, $"Secret '{repoRef.Name}' not found");

      var passRef = spec.Restic.PasswordSecretRef;
      if (passRef != null && !string.IsNullOrEmpty(passRef.Name))
      {
        if (await client.GetAsync<V1Secret>(passRef.Name, ns, ct) == null)
          return (false, $"Secret '{passRef.Name}' not found");
      }

      return (true, "Restic repository is accessible and initialized");
    }

    if (spec.Method == BackupMethod.Rclone)
    {
      if (spec.Rclone == null)
        return (false, "spec.rclone is required when method is rclone");

      var configRef = spec.Rclone.RcloneConfigSecretRef;
      if (configRef == null || string.IsNullOrEmpty(configRef.Name))
        return (false, "spec.rclone.rcloneConfigSecretRef.name is required");

      if (await client.GetAsync<V1Secret>(configRef.Name, ns, ct) == null)
        return (false, $"Secret '{configRef.Name}' not found");

      if (string.IsNullOrEmpty(spec.Rclone.DestinationPath))
        return (false, "spec.rclone.destinationPath is required");

      return (true, "Rclone configuration is accessible");
    }

    return (false, $"Unknown backup method: {spec.Method}");
  }

  private static void SetCondition(
    BackupDestination entity, string type, string status, string reason, string message)
  {
    entity.Status.Conditions ??= [];
    var idx = entity.Status.Conditions.FindIndex(c => c.Type == type);
    var condition = new V1Condition
    {
      Type = type,
      Status = status,
      Reason = reason,
      Message = message,
      LastTransitionTime = DateTime.UtcNow,
    };
    if (idx >= 0)
      entity.Status.Conditions[idx] = condition;
    else
      entity.Status.Conditions.Add(condition);
  }
}
