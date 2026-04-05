using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Finalizer;
using SurrealDb.Operator.Crd;
using Microsoft.Extensions.Logging;

namespace SurrealDb.Operator.Finalizers;

/// <summary>
/// Finalizer for SurrealDbCluster. Handles cleanup of any resources not covered by
/// Kubernetes owner references (e.g. cross-namespace resources or external state).
/// Resources in the same namespace with owner references are automatically deleted
/// by the Kubernetes garbage collector when the cluster CR is removed.
/// </summary>
public class SurrealDbClusterFinalizer(
  ILogger<SurrealDbClusterFinalizer> logger
) : IEntityFinalizer<SurrealDbCluster>
{
  public Task<ReconciliationResult<SurrealDbCluster>> FinalizeAsync(
    SurrealDbCluster entity, CancellationToken cancellationToken)
  {
    logger.LogInformation(
      "Finalizing SurrealDbCluster {Namespace}/{Name}",
      entity.Metadata.NamespaceProperty,
      entity.Metadata.Name);

    // All managed resources carry owner references, so Kubernetes cascading delete
    // handles cleanup automatically. This finalizer serves as an extension point for
    // future cross-namespace or external resource cleanup.

    return Task.FromResult(ReconciliationResult<SurrealDbCluster>.Success(entity));
  }
}
