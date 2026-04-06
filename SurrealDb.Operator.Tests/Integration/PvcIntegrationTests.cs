using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// End-to-end integration tests for PVC auto-creation when storage.backend=rocksdb
/// and persistence.enabled=true. These tests require a Kubernetes cluster with a default
/// StorageClass and are skipped automatically when none is available.
/// </summary>
public class PvcIntegrationTests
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
  /// Returns the name of the default StorageClass, or null when none exists.
  /// Tests that require dynamic PVC provisioning call this and return early when null.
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
  public async Task RocksDb_WithPersistenceEnabled_AutoCreatesPvc()
  {
    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return;

    var name = "inttest-pvc-create";
    await CreateRocksDbClusterAsync(name, storageClass, size: "1Gi");

    var pvcName = $"{name}-data";
    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1PersistentVolumeClaim>(pvcName, Fixture.Namespace),
      pvc => pvc is not null,
      $"PVC {pvcName} was not auto-created within timeout");

    var pvc = await Fixture.Client.GetAsync<V1PersistentVolumeClaim>(pvcName, Fixture.Namespace);
    await Assert.That(pvc).IsNotNull();
    await Assert.That(pvc!.Metadata.Name).IsEqualTo(pvcName);
  }

  [Test]
  public async Task RocksDb_AutoCreatedPvc_HasOwnerReference()
  {
    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return;

    var name = "inttest-pvc-owner";
    await CreateRocksDbClusterAsync(name, storageClass, size: "1Gi");

    var pvcName = $"{name}-data";
    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1PersistentVolumeClaim>(pvcName, Fixture.Namespace),
      pvc => pvc is not null,
      $"PVC {pvcName} not created within timeout");

    var pvc = await Fixture.Client.GetAsync<V1PersistentVolumeClaim>(pvcName, Fixture.Namespace);
    await Assert.That(pvc).IsNotNull();
    await Assert.That(pvc!.Metadata.OwnerReferences).IsNotNull();
    var ownerRef = pvc.Metadata.OwnerReferences!.FirstOrDefault(r => r.Name == name);
    await Assert.That(ownerRef).IsNotNull();
    await Assert.That(ownerRef!.Controller).IsEqualTo(true);
  }

  [Test]
  public async Task RocksDb_Deployment_HasDataVolumeMountAtSlashData()
  {
    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return;

    var name = "inttest-pvc-mount";
    await CreateRocksDbClusterAsync(name, storageClass, size: "1Gi");

    var depName = KubernetesExtensions.GetDeploymentName(name);
    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace),
      dep => dep is not null,
      "Deployment not created within timeout");

    var dep = await Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace);
    await Assert.That(dep).IsNotNull();

    var container = dep!.Spec.Template.Spec.Containers.First(c => c.Name == "surrealdb");
    var dataMount = container.VolumeMounts?.FirstOrDefault(m => m.MountPath == "/data");
    await Assert.That(dataMount).IsNotNull();
    await Assert.That(dataMount!.Name).IsEqualTo("data");
  }

  [Test]
  public async Task RocksDb_DeleteCluster_CascadeDeletesPvc()
  {
    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return;

    var name = "inttest-pvc-cascade";
    await CreateRocksDbClusterAsync(name, storageClass, size: "1Gi");

    var pvcName = $"{name}-data";
    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1PersistentVolumeClaim>(pvcName, Fixture.Namespace),
      pvc => pvc is not null,
      $"PVC {pvcName} not created before delete test");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    await Fixture.Client.DeleteAsync(cluster!);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1PersistentVolumeClaim>(pvcName, Fixture.Namespace),
      pvc => pvc is null,
      $"PVC {pvcName} was not removed after cluster deletion");
  }

  private static async Task CreateRocksDbClusterAsync(string name, string storageClass, string size)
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
            Size = size,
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
