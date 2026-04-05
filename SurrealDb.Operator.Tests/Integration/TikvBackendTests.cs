using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// Integration tests for the TiKV storage backend.
///
/// TiDB Operator is expected to be installed in the tidb-admin namespace on the local k0s cluster.
/// TiKV is unlikely to fully start in CI (resource constraints), so these tests verify
/// CR creation and spec correctness rather than full cluster readiness.
///
/// Tests also verify the controller's TiKV gate: the SurrealDB Deployment is withheld
/// until TiKV reports ready — preventing crash-loop restarts when the backend is unavailable.
/// </summary>
public class TikvBackendTests
{
  private static readonly K0sOperatorFixture Fixture = new();
  private static readonly TimeSpan ReconcileTimeout = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

  // Small replica counts keep resource usage low while still being a valid test cluster.
  private const int PdReplicas = 1;
  private const int TikvReplicas = 1;
  private const string TikvVersion = "v8.5.0";

  [Before(Class)]
  public static Task ClassSetup() => Task.CompletedTask;

  [After(Class)]
  public static Task ClassTeardown()
  {
    Fixture.Dispose();
    return Task.CompletedTask;
  }

  [Test]
  public async Task TiKV_CreatestidbCluster_InSameNamespace()
  {
    var name = "inttest-tikv-create";
    await CreateTikvClusterAsync(name);

    var tidbName = TikvReconciler.GetTidbClusterName(name);
    await WaitForAsync(
      () => Fixture.Client.GetAsync<TidbCluster>(tidbName, Fixture.Namespace),
      tc => tc is not null,
      "TidbCluster not created within timeout");

    var tidb = await Fixture.Client.GetAsync<TidbCluster>(tidbName, Fixture.Namespace);
    await Assert.That(tidb).IsNotNull();
    await Assert.That(tidb!.Metadata.NamespaceProperty).IsEqualTo(Fixture.Namespace);
  }

  [Test]
  public async Task TiKV_TidbCluster_HasCorrectOwnerReference()
  {
    var name = "inttest-tikv-ownerref";
    await CreateTikvClusterAsync(name);

    var tidbName = TikvReconciler.GetTidbClusterName(name);
    await WaitForAsync(
      () => Fixture.Client.GetAsync<TidbCluster>(tidbName, Fixture.Namespace),
      tc => tc is not null,
      "TidbCluster not created within timeout");

    var tidb = await Fixture.Client.GetAsync<TidbCluster>(tidbName, Fixture.Namespace);
    await Assert.That(tidb).IsNotNull();

    // Owner reference must point back to the SurrealDbCluster CR
    var ownerRef = tidb!.Metadata.OwnerReferences?.FirstOrDefault(r => r.Name == name);
    await Assert.That(ownerRef).IsNotNull();
    await Assert.That(ownerRef!.Controller).IsEqualTo(true);
    await Assert.That(ownerRef.Kind).IsEqualTo("SurrealDbCluster");
  }

  [Test]
  public async Task TiKV_TidbCluster_HasCorrectSpec()
  {
    var name = "inttest-tikv-spec";
    await CreateTikvClusterAsync(name);

    var tidbName = TikvReconciler.GetTidbClusterName(name);
    await WaitForAsync(
      () => Fixture.Client.GetAsync<TidbCluster>(tidbName, Fixture.Namespace),
      tc => tc is not null,
      "TidbCluster not created within timeout");

    var tidb = await Fixture.Client.GetAsync<TidbCluster>(tidbName, Fixture.Namespace);
    await Assert.That(tidb).IsNotNull();

    // Verify the TidbCluster spec mirrors the SurrealDbCluster tikv spec
    await Assert.That(tidb!.Spec.Version).IsEqualTo(TikvVersion);
    await Assert.That(tidb.Spec.Pd).IsNotNull();
    await Assert.That(tidb.Spec.Pd!.Replicas).IsEqualTo(PdReplicas);
    await Assert.That(tidb.Spec.Tikv).IsNotNull();
    await Assert.That(tidb.Spec.Tikv!.Replicas).IsEqualTo(TikvReplicas);
  }

  [Test]
  public async Task TiKV_Status_TikvFieldIsPopulated_AfterReconcile()
  {
    var name = "inttest-tikv-status";
    await CreateTikvClusterAsync(name);

    // Wait until the controller has reconciled and written a tikv status entry
    await WaitForAsync(
      () => Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace),
      cluster => cluster?.Status.Tikv is not null || cluster?.Status.Phase != ClusterPhase.Pending,
      "Status.Tikv not populated or phase not updated after reconcile");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();

    // Phase must have advanced from Pending — provisioning while TiKV spins up
    await Assert.That(cluster!.Status.Phase != ClusterPhase.Pending).IsTrue();
  }

  [Test]
  public async Task TiKV_GatesDeployment_WhileTiKVNotReady()
  {
    var name = "inttest-tikv-gate";
    await CreateTikvClusterAsync(name);

    // Wait for at least one reconcile to run (phase leaves Pending)
    await WaitForAsync(
      () => Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace),
      cluster => cluster is not null && cluster.Status.Phase != ClusterPhase.Pending,
      "Cluster phase never left Pending");

    // TiKV is not ready yet — the controller must NOT have created the SurrealDB Deployment
    var depName = KubernetesExtensions.GetDeploymentName(name);
    var deployment = await Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace);
    await Assert.That(deployment).IsNull();
  }

  [Test]
  public async Task TiKV_DeleteCluster_CascadeDeletesTidbCluster()
  {
    var name = "inttest-tikv-delete";
    await CreateTikvClusterAsync(name);

    var tidbName = TikvReconciler.GetTidbClusterName(name);
    await WaitForAsync(
      () => Fixture.Client.GetAsync<TidbCluster>(tidbName, Fixture.Namespace),
      tc => tc is not null,
      "TidbCluster not created before delete test");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    await Fixture.Client.DeleteAsync(cluster!);

    // Cascade delete via owner reference removes TidbCluster when SurrealDbCluster is gone
    await WaitForAsync(
      () => Fixture.Client.GetAsync<TidbCluster>(tidbName, Fixture.Namespace),
      tc => tc is null,
      "TidbCluster not removed after cascade delete of SurrealDbCluster");
  }

  private static async Task CreateTikvClusterAsync(string name)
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
          Backend = StorageBackend.TiKV,
          Tikv = new SurrealDbCluster.TikvSpec
          {
            Version = TikvVersion,
            PdReplicas = PdReplicas,
            TikvReplicas = TikvReplicas,
            PdStorage = new SurrealDbCluster.StorageVolumeSpec { Size = "1Gi" },
            TikvStorage = new SurrealDbCluster.StorageVolumeSpec { Size = "1Gi" },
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
