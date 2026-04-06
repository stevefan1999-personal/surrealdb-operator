using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// Integration tests for the RocksDB storage backend.
/// Verifies the operator creates a Deployment with the correct volume mounts and
/// container arguments for the rocksdb:// backend path.
///
/// These tests require a Kubernetes cluster with a default StorageClass; they are skipped
/// automatically when no default StorageClass is available.
/// </summary>
public class RocksDbBackendTests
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

  /// <summary>
  /// Returns the name of the default StorageClass, or null if none exists.
  /// Used to skip tests that require dynamic PVC provisioning.
  /// </summary>
  private static string? GetDefaultStorageClass()
  {
    try
    {
      using var p = System.Diagnostics.Process.Start(
        new System.Diagnostics.ProcessStartInfo(
          "kubectl",
          "get storageclass -o jsonpath={.items[?(@.metadata.annotations.storageclass\\.kubernetes\\.io/is-default-class==\"true\")].metadata.name}")
        {
          RedirectStandardOutput = true,
          RedirectStandardError = true,
          UseShellExecute = false,
        })!;
      p.WaitForExit();
      var name = p.StandardOutput.ReadToEnd().Trim();
      return string.IsNullOrEmpty(name) ? null : name;
    }
    catch
    {
      return null;
    }
  }

  [Test]
  public async Task RocksDb_CreatesDeployment_WithDataVolumeMount()
  {
    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return; // no default StorageClass — skip rather than fail

    var name = "inttest-rocksdb-mount";
    await CreateRocksDbClusterAsync(name, storageClass);

    var depName = KubernetesExtensions.GetDeploymentName(name);
    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace),
      dep => dep is not null,
      "Deployment not created within timeout");

    var dep = await Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace);
    await Assert.That(dep).IsNotNull();

    var container = dep!.Spec.Template.Spec.Containers
      .First(c => c.Name == "surrealdb");

    // Verify the /data volume mount exists on the surrealdb container
    var dataMount = container.VolumeMounts?.FirstOrDefault(m => m.MountPath == "/data");
    await Assert.That(dataMount).IsNotNull();
    await Assert.That(dataMount!.Name).IsEqualTo("data");
  }

  [Test]
  public async Task RocksDb_CreatesDeployment_WithPvcVolumeReference()
  {
    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return;

    var name = "inttest-rocksdb-pvc";
    await CreateRocksDbClusterAsync(name, storageClass);

    var depName = KubernetesExtensions.GetDeploymentName(name);
    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace),
      dep => dep is not null,
      "Deployment not created within timeout");

    var dep = await Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace);
    await Assert.That(dep).IsNotNull();

    // The operator wires the "data" volume to a PVC named "{cluster-name}-data"
    var dataVolume = dep!.Spec.Template.Spec.Volumes?
      .FirstOrDefault(v => v.Name == "data");
    await Assert.That(dataVolume).IsNotNull();
    await Assert.That(dataVolume!.PersistentVolumeClaim).IsNotNull();
    await Assert.That(dataVolume.PersistentVolumeClaim!.ClaimName)
      .IsEqualTo($"{name}-data");
  }

  [Test]
  public async Task RocksDb_ContainerArgs_IncludeRocksDbBackendPath()
  {
    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return;

    var name = "inttest-rocksdb-args";
    await CreateRocksDbClusterAsync(name, storageClass);

    var depName = KubernetesExtensions.GetDeploymentName(name);
    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace),
      dep => dep is not null,
      "Deployment not created within timeout");

    var dep = await Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace);
    var container = dep!.Spec.Template.Spec.Containers.First(c => c.Name == "surrealdb");

    // Container args must end with the rocksdb backend path
    await Assert.That(container.Args).IsNotNull();
    await Assert.That(container.Args!.Any(a => a.StartsWith("rocksdb://"))).IsTrue();
  }

  [Test]
  public async Task RocksDb_SetsStatusConditions_AfterReconcile()
  {
    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return;

    var name = "inttest-rocksdb-status";
    await CreateRocksDbClusterAsync(name, storageClass);

    // Conditions should be set once reconcile runs (even without PVC/pod ready)
    await WaitForAsync(
      () => Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace),
      cluster => cluster?.Status.Conditions?.Any() == true,
      "Status.Conditions not set after reconcile");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    // With no running pods Ready should be False
    var readyCondition = cluster!.Status.Conditions!.SingleOrDefault(c => c.Type == "Ready");
    await Assert.That(readyCondition).IsNotNull();
    await Assert.That(readyCondition!.Status).IsEqualTo("False");
  }

  private static async Task CreateRocksDbClusterAsync(string name, string storageClass)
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
        Storage = new SurrealDbCluster.StorageSpec
        {
          Backend = StorageBackend.RocksDb,
          Persistence = new SurrealDbCluster.PersistenceSpec
          {
            Enabled = true,
            StorageClassName = storageClass,
            Size = "1Gi",
          },
        },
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
