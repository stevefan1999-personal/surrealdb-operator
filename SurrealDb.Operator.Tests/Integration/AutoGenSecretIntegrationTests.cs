using System.Text;
using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// Integration tests verifying that the operator auto-generates a root credential Secret
/// when a SurrealDbCluster is created without an auth spec.
/// Requires a reachable Kubernetes cluster via the active kubectl context or `KUBECONFIG`.
/// </summary>
public class AutoGenSecretIntegrationTests
{
  private static readonly KubernetesOperatorFixture Fixture = new();
  private static readonly TimeSpan ReconcileTimeout = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

  [Before(Class)]
  public static Task ClassSetup() => Task.CompletedTask;

  [After(Class)]
  public static Task ClassTeardown()
  {
    Fixture.Dispose();
    return Task.CompletedTask;
  }

  [Test]
  public async Task CreateCluster_WithoutAuth_AutoCreatesAuthSecret()
  {
    var name = "autogen-basic";
    await CreateClusterWithoutAuthAsync(name);

    var secretName = KubernetesExtensions.GetAuthSecretName(name);
    V1Secret? secret = null;

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Secret>(secretName, Fixture.Namespace),
      s => { secret = s; return s is not null; },
      $"Secret {secretName} not created within timeout");

    await Assert.That(secret).IsNotNull();
    await Assert.That(secret!.Data).IsNotNull();
    await Assert.That(secret.Data!.ContainsKey("username")).IsTrue();
    await Assert.That(secret.Data.ContainsKey("password")).IsTrue();

    var username = Encoding.UTF8.GetString(secret.Data["username"]);
    var password = Encoding.UTF8.GetString(secret.Data["password"]);
    await Assert.That(username).IsEqualTo("root");
    await Assert.That(string.IsNullOrEmpty(password)).IsFalse();
  }

  [Test]
  public async Task CreateCluster_WithoutAuth_CreatesDeployment()
  {
    var name = "autogen-deploy";
    await CreateClusterWithoutAuthAsync(name);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(
        KubernetesExtensions.GetDeploymentName(name), Fixture.Namespace),
      dep => dep is not null,
      "Deployment not created within timeout");

    var deployment = await Fixture.Client.GetAsync<V1Deployment>(
      KubernetesExtensions.GetDeploymentName(name), Fixture.Namespace);
    await Assert.That(deployment).IsNotNull();
  }

  [Test]
  public async Task CreateCluster_WithoutAuth_SetsStatusAuthGeneratedSecretName()
  {
    var name = "autogen-status";
    await CreateClusterWithoutAuthAsync(name);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace),
      cluster => cluster?.Status.Auth?.GeneratedSecretName is not null,
      "status.auth.generatedSecretName not populated within timeout");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    await Assert.That(cluster!.Status.Auth).IsNotNull();
    await Assert.That(cluster.Status.Auth!.GeneratedSecretName)
      .IsEqualTo(KubernetesExtensions.GetAuthSecretName(name));
  }

  private static async Task CreateClusterWithoutAuthAsync(string name)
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
        Surrealdb = new SurrealDbCluster.SurrealDbSpec { Replicas = 1 },
        Storage = new SurrealDbCluster.StorageSpec { Backend = StorageBackend.Memory },
        // Auth intentionally absent — operator must auto-generate credentials.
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
