using k8s;
using k8s.Models;

namespace SurrealDb.Operator.Extensions;

/// <summary>
/// Thin abstraction over <see cref="IKubernetes.CustomObjects"/> that exposes only
/// the small surface this operator needs and — crucially — uses interface methods
/// instead of extension methods so call sites are mockable with NSubstitute.
/// </summary>
public interface IKubernetesCustomObjects
{
  Task<object> GetAsync(string group, string version, string ns, string plural,
    string name, CancellationToken cancellationToken);

  Task<object> CreateAsync(object? body, string group, string version, string ns,
    string plural, CancellationToken cancellationToken);

  Task<object> PatchAsync(V1Patch patch, string group, string version, string ns,
    string plural, string name, string? fieldManager = null, bool? force = null,
    CancellationToken cancellationToken = default);

  Task<object> PatchStatusAsync(V1Patch patch, string group, string version,
    string ns, string plural, string name, CancellationToken cancellationToken);

  Task<object> DeleteAsync(string group, string version, string ns, string plural,
    string name, CancellationToken cancellationToken);
}

public sealed class KubernetesCustomObjects(IKubernetes kubernetes) : IKubernetesCustomObjects
{
  public Task<object> GetAsync(string group, string version, string ns, string plural,
    string name, CancellationToken cancellationToken) =>
    kubernetes.CustomObjects.GetNamespacedCustomObjectAsync(
      group, version, ns, plural, name, cancellationToken: cancellationToken);

  public Task<object> CreateAsync(object? body, string group, string version, string ns,
    string plural, CancellationToken cancellationToken) =>
    kubernetes.CustomObjects.CreateNamespacedCustomObjectAsync(
      body, group, version, ns, plural, cancellationToken: cancellationToken);

  public Task<object> PatchAsync(V1Patch patch, string group, string version, string ns,
    string plural, string name, string? fieldManager = null, bool? force = null,
    CancellationToken cancellationToken = default) =>
    kubernetes.CustomObjects.PatchNamespacedCustomObjectAsync(
      patch, group, version, ns, plural, name,
      fieldManager: fieldManager, force: force, cancellationToken: cancellationToken);

  public Task<object> PatchStatusAsync(V1Patch patch, string group, string version,
    string ns, string plural, string name, CancellationToken cancellationToken) =>
    kubernetes.CustomObjects.PatchNamespacedCustomObjectStatusAsync(
      patch, group, version, ns, plural, name, cancellationToken: cancellationToken);

  public Task<object> DeleteAsync(string group, string version, string ns, string plural,
    string name, CancellationToken cancellationToken) =>
    kubernetes.CustomObjects.DeleteNamespacedCustomObjectAsync(
      group, version, ns, plural, name, cancellationToken: cancellationToken);
}
