using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SurrealDb.Operator.Controllers;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests;

public class PvcAutoCreationTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private readonly SurrealDbClusterController _controller;

  public PvcAutoCreationTests()
  {
    _controller = new SurrealDbClusterController(
      _client,
      NullLogger<SurrealDbClusterController>.Instance);
  }

  private static SurrealDbCluster MakeRocksDbCluster(
    string name = "test-cluster",
    string ns = "default",
    Action<SurrealDbCluster.PersistenceSpec>? configurePersistence = null)
  {
    var persistence = new SurrealDbCluster.PersistenceSpec { Enabled = true };
    configurePersistence?.Invoke(persistence);

    return new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Uid = "test-uid-1234",
      },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Storage = new SurrealDbCluster.StorageSpec
        {
          Backend = StorageBackend.RocksDb,
          Persistence = persistence,
        },
      },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };
  }

  private static SurrealDbCluster MakeClusterWithBackend(
    StorageBackend backend,
    string name = "test-cluster",
    string ns = "default")
  {
    return new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Uid = "test-uid-1234",
      },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Storage = new SurrealDbCluster.StorageSpec { Backend = backend },
      },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };
  }

  // Sets up all GetAsync mocks an empty reconcile touches for a RocksDB cluster.
  // existingPvc controls what GetAsync<V1PersistentVolumeClaim> returns.
  private void SetupEmptyRocksDbCluster(V1PersistentVolumeClaim? existingPvc = null)
  {
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Secret?)null);
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);
    _client.GetAsync<V1PersistentVolumeClaim>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns(existingPvc);
  }

  private void SetupEmptyMemoryOrTikvCluster()
  {
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Secret?)null);
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);
  }

  // rocksdb + persistence.enabled → creates PVC "{name}-data" ─────────────────

  [Test]
  public async Task ReconcileAsync_CreatesPvc_WhenRocksDbAndPersistenceEnabled()
  {
    var cluster = MakeRocksDbCluster();
    SetupEmptyRocksDbCluster();

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<V1PersistentVolumeClaim>(pvc => pvc.Metadata.Name == "test-cluster-data"),
      Arg.Any<CancellationToken>());
  }

  // PVC has correct size from persistence.size ─────────────────────────────────

  [Test]
  public async Task ReconcileAsync_PvcHasCorrectSize()
  {
    var cluster = MakeRocksDbCluster(configurePersistence: p => p.Size = "5Gi");
    SetupEmptyRocksDbCluster();

    V1PersistentVolumeClaim? captured = null;
    _client.When(c => c.CreateAsync(Arg.Any<V1PersistentVolumeClaim>(), Arg.Any<CancellationToken>()))
           .Do(ci => captured = ci.Arg<V1PersistentVolumeClaim>());

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await Assert.That(captured).IsNotNull();
    var storageRequest = captured!.Spec.Resources.Requests["storage"];
    await Assert.That(storageRequest.ToString()).IsEqualTo("5Gi");
  }

  // PVC has correct storageClassName when specified ─────────────────────────────

  [Test]
  public async Task ReconcileAsync_PvcHasCorrectStorageClassName()
  {
    var cluster = MakeRocksDbCluster(
      configurePersistence: p => p.StorageClassName = "fast-ssd");
    SetupEmptyRocksDbCluster();

    V1PersistentVolumeClaim? captured = null;
    _client.When(c => c.CreateAsync(Arg.Any<V1PersistentVolumeClaim>(), Arg.Any<CancellationToken>()))
           .Do(ci => captured = ci.Arg<V1PersistentVolumeClaim>());

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await Assert.That(captured).IsNotNull();
    await Assert.That(captured!.Spec.StorageClassName).IsEqualTo("fast-ssd");
  }

  // PVC has correct accessModes ─────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_PvcHasCorrectAccessModes()
  {
    var cluster = MakeRocksDbCluster(
      configurePersistence: p => p.AccessModes = ["ReadWriteOnce"]);
    SetupEmptyRocksDbCluster();

    V1PersistentVolumeClaim? captured = null;
    _client.When(c => c.CreateAsync(Arg.Any<V1PersistentVolumeClaim>(), Arg.Any<CancellationToken>()))
           .Do(ci => captured = ci.Arg<V1PersistentVolumeClaim>());

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await Assert.That(captured).IsNotNull();
    await Assert.That(captured!.Spec.AccessModes).IsNotNull();
    await Assert.That(captured!.Spec.AccessModes!.Single()).IsEqualTo("ReadWriteOnce");
  }

  // PVC has owner reference back to SurrealDbCluster ───────────────────────────

  [Test]
  public async Task ReconcileAsync_PvcHasOwnerReference()
  {
    var cluster = MakeRocksDbCluster();
    SetupEmptyRocksDbCluster();

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<V1PersistentVolumeClaim>(pvc =>
        pvc.Metadata.OwnerReferences != null &&
        pvc.Metadata.OwnerReferences.Any(r =>
          r.Name == "test-cluster" && r.Controller == true)),
      Arg.Any<CancellationToken>());
  }

  // existing PVC → no duplicate creation (idempotent) ──────────────────────────

  [Test]
  public async Task ReconcileAsync_DoesNotCreatePvc_WhenPvcAlreadyExists()
  {
    var existingPvc = new V1PersistentVolumeClaim
    {
      Metadata = new V1ObjectMeta { Name = "test-cluster-data" },
    };
    var cluster = MakeRocksDbCluster();
    SetupEmptyRocksDbCluster(existingPvc: existingPvc);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(
      Arg.Any<V1PersistentVolumeClaim>(),
      Arg.Any<CancellationToken>());
  }

  // existingClaimName set → no PVC created ─────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_DoesNotCreatePvc_WhenExistingClaimNameSet()
  {
    var cluster = MakeRocksDbCluster(
      configurePersistence: p => p.ExistingClaimName = "my-existing-pvc");
    SetupEmptyRocksDbCluster();

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(
      Arg.Any<V1PersistentVolumeClaim>(),
      Arg.Any<CancellationToken>());
  }

  // existingClaimName set → Deployment volume uses existingClaimName ────────────

  [Test]
  public async Task ReconcileAsync_DeploymentVolumeUsesExistingClaimName_WhenExistingClaimNameSet()
  {
    var cluster = MakeRocksDbCluster(
      configurePersistence: p => p.ExistingClaimName = "my-existing-pvc");
    SetupEmptyRocksDbCluster();

    V1Deployment? capturedDeployment = null;
    _client.When(c => c.CreateAsync(Arg.Any<V1Deployment>(), Arg.Any<CancellationToken>()))
           .Do(ci => capturedDeployment = ci.Arg<V1Deployment>());

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await Assert.That(capturedDeployment).IsNotNull();
    var dataVolume = capturedDeployment!.Spec.Template.Spec.Volumes?
      .FirstOrDefault(v => v.Name == "data");
    await Assert.That(dataVolume).IsNotNull();
    await Assert.That(dataVolume!.PersistentVolumeClaim).IsNotNull();
    await Assert.That(dataVolume.PersistentVolumeClaim!.ClaimName).IsEqualTo("my-existing-pvc");
  }

  // memory backend → no PVC created ────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_DoesNotCreatePvc_WhenMemoryBackend()
  {
    var cluster = MakeClusterWithBackend(StorageBackend.Memory);
    SetupEmptyMemoryOrTikvCluster();

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(
      Arg.Any<V1PersistentVolumeClaim>(),
      Arg.Any<CancellationToken>());
  }

  // tikv backend → no PVC created ──────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_DoesNotCreatePvc_WhenTikvBackend()
  {
    var cluster = MakeClusterWithBackend(StorageBackend.TiKV);
    SetupEmptyMemoryOrTikvCluster();

    // TikvReconciler creates three v2 CRs (Cluster, PDGroup, TiKVGroup), then reads
    // PDGroup and TiKVGroup status. All returning null causes BuildResult to report
    // IsReady=false, making the controller return early before PVC reconciliation.
    _client.GetAsync<TikvCluster>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((TikvCluster?)null);
    _client.GetAsync<TikvPDGroup>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((TikvPDGroup?)null);
    _client.GetAsync<TikvTiKVGroup>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((TikvTiKVGroup?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(
      Arg.Any<V1PersistentVolumeClaim>(),
      Arg.Any<CancellationToken>());
  }
}
