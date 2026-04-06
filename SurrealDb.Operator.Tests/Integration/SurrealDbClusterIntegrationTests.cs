using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// End-to-end integration tests running the operator in-process against the active Kubernetes cluster.
/// Each test creates its own SurrealDbCluster CR with a unique name to avoid interference.
/// </summary>
public class SurrealDbClusterIntegrationTests
{
  private static readonly KubernetesOperatorFixture Fixture = new();
  private static readonly TimeSpan ReconcileTimeout = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

  [Before(Class)]
  public static Task ClassSetup() => Task.CompletedTask; // constructor handles all setup synchronously

  [After(Class)]
  public static Task ClassTeardown()
  {
    Fixture.Dispose();
    return Task.CompletedTask;
  }

  [Test]
  public async Task CreateCluster_WithMemoryBackend_CreatesDeploymentServiceAccountAndConfigMap()
  {
    var name = "inttest-create";
    await CreateMemoryClusterAsync(name);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(
        KubernetesExtensions.GetDeploymentName(name), Fixture.Namespace),
      dep => dep is not null,
      "Deployment not created within timeout");

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Service>(
        KubernetesExtensions.GetServiceName(name), Fixture.Namespace),
      svc => svc is not null,
      "Service not created within timeout");

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1ServiceAccount>(name, Fixture.Namespace),
      sa => sa is not null,
      "ServiceAccount not created within timeout");

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1ConfigMap>(
        KubernetesExtensions.GetConfigMapName(name), Fixture.Namespace),
      cm => cm is not null,
      "ConfigMap not created within timeout");
  }

  [Test]
  public async Task CreateCluster_SetsStatusConditions_AfterReconcile()
  {
    var name = "inttest-status";
    await CreateMemoryClusterAsync(name);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace),
      cluster => cluster?.Status.Conditions?.Any() == true,
      "Status.Conditions not set after reconcile");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    await Assert.That(cluster!.Status.Conditions).IsNotNull();
    var readyCondition = cluster.Status.Conditions!.SingleOrDefault(c => c.Type == "Ready");
    await Assert.That(readyCondition).IsNotNull();
  }

  [Test]
  public async Task ScaleReplicas_UpdatesDeploymentSpec()
  {
    var name = "inttest-scale";
    await CreateMemoryClusterAsync(name, replicas: 1);
    var depName = KubernetesExtensions.GetDeploymentName(name);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace),
      dep => dep is not null,
      "Initial Deployment not created");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    cluster!.Spec.Surrealdb.Replicas = 2;
    await Fixture.Client.UpdateAsync(cluster);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace),
      dep => dep?.Spec.Replicas == 2,
      "Deployment replica count not updated to 2 after scale");

    var scaled = await Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace);
    await Assert.That(scaled!.Spec.Replicas).IsEqualTo(2);
  }

  [Test]
  public async Task DeleteCluster_CascadeDeletesOwnedResources()
  {
    var name = "inttest-delete";
    await CreateMemoryClusterAsync(name);
    var depName = KubernetesExtensions.GetDeploymentName(name);
    var svcName = KubernetesExtensions.GetServiceName(name);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace),
      dep => dep is not null,
      "Deployment not created before delete test");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    await Fixture.Client.DeleteAsync(cluster!);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace),
      dep => dep is null,
      "Deployment not removed after cluster deletion");

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Service>(svcName, Fixture.Namespace),
      svc => svc is null,
      "Service not removed after cluster deletion");
  }

  private static async Task CreateMemoryClusterAsync(string name, int replicas = 1)
  {
    await Fixture.Client.CreateAsync(new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = Fixture.Namespace,
      },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Surrealdb = new SurrealDbCluster.SurrealDbSpec { Replicas = replicas },
        Storage = new SurrealDbCluster.StorageSpec { Backend = StorageBackend.Memory },
      },
    });
  }

  private static async Task WaitForAsync<T>(
    Func<Task<T>> getValue,
    Func<T, bool> condition,
    string timeoutMessage)
  {
    var deadline = DateTimeOffset.UtcNow + ReconcileTimeout;
    while (DateTimeOffset.UtcNow < deadline)
    {
      if (condition(await getValue()))
        return;
      await Task.Delay(PollInterval);
    }
    throw new TimeoutException(timeoutMessage);
  }
}
