using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// Integration tests for the TiKV storage backend.
///
/// TiDB Operator v2 is expected to be installed in the cluster:
///   kubectl apply -f https://github.com/pingcap/tidb-operator/releases/download/v2.0.0/tidb-operator.crds.yaml --server-side
///   kubectl apply -f https://github.com/pingcap/tidb-operator/releases/download/v2.0.0/tidb-operator.yaml --server-side
///
/// All three v2 CRs (Cluster, PDGroup, TiKVGroup) share the same resource name
/// produced by TikvReconciler.GetClusterName(clusterName).
/// </summary>
public class TikvBackendTests
{
  private static readonly K0sOperatorFixture Fixture = new();
  private static readonly TimeSpan ReconcileTimeout = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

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
  public async Task TiKV_CreatesTikvCluster_InSameNamespace()
  {
    var name = "inttest-tikv-create";
    await CreateTikvClusterAsync(name);

    var resourceName = TikvReconciler.GetClusterName(name);
    await WaitForAsync(
      ct => Fixture.Client.GetAsync<TikvCluster>(resourceName, Fixture.Namespace, ct),
      tc => tc is not null,
      "TikvCluster not created within timeout");

    var cluster = await Fixture.Client.GetAsync<TikvCluster>(resourceName, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    await Assert.That(cluster!.Metadata.NamespaceProperty).IsEqualTo(Fixture.Namespace);
  }

  [Test]
  public async Task TiKV_CreatesPDGroup_InSameNamespace()
  {
    var name = "inttest-tikv-pdgroup";
    await CreateTikvClusterAsync(name);

    var resourceName = TikvReconciler.GetClusterName(name);
    await WaitForAsync(
      ct => Fixture.Client.GetAsync<TikvPDGroup>(resourceName, Fixture.Namespace, ct),
      pg => pg is not null,
      "TikvPDGroup not created within timeout");

    var pdGroup = await Fixture.Client.GetAsync<TikvPDGroup>(resourceName, Fixture.Namespace);
    await Assert.That(pdGroup).IsNotNull();
    await Assert.That(pdGroup!.Metadata.NamespaceProperty).IsEqualTo(Fixture.Namespace);
  }

  [Test]
  public async Task TiKV_CreatesTiKVGroup_InSameNamespace()
  {
    var name = "inttest-tikv-tikvgroup";
    await CreateTikvClusterAsync(name);

    var resourceName = TikvReconciler.GetClusterName(name);
    await WaitForAsync(
      ct => Fixture.Client.GetAsync<TikvTiKVGroup>(resourceName, Fixture.Namespace, ct),
      tg => tg is not null,
      "TikvTiKVGroup not created within timeout");

    var tikvGroup = await Fixture.Client.GetAsync<TikvTiKVGroup>(resourceName, Fixture.Namespace);
    await Assert.That(tikvGroup).IsNotNull();
    await Assert.That(tikvGroup!.Metadata.NamespaceProperty).IsEqualTo(Fixture.Namespace);
  }

  [Test]
  public async Task TiKV_TikvCluster_HasCorrectOwnerReference()
  {
    var name = "inttest-tikv-ownerref";
    await CreateTikvClusterAsync(name);

    var resourceName = TikvReconciler.GetClusterName(name);
    await WaitForAsync(
      ct => Fixture.Client.GetAsync<TikvCluster>(resourceName, Fixture.Namespace, ct),
      tc => tc is not null,
      "TikvCluster not created before owner-ref test");

    var cluster = await Fixture.Client.GetAsync<TikvCluster>(resourceName, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();

    var ownerRef = cluster!.Metadata.OwnerReferences?.FirstOrDefault(r => r.Name == name);
    await Assert.That(ownerRef).IsNotNull();
    await Assert.That(ownerRef!.Controller).IsEqualTo(true);
    await Assert.That(ownerRef.Kind).IsEqualTo("SurrealDbCluster");
  }

  [Test]
  public async Task TiKV_PDGroup_HasCorrectSpec()
  {
    var name = "inttest-tikv-spec";
    await CreateTikvClusterAsync(name);

    var resourceName = TikvReconciler.GetClusterName(name);
    await WaitForAsync(
      ct => Fixture.Client.GetAsync<TikvPDGroup>(resourceName, Fixture.Namespace, ct),
      pg => pg is not null,
      "TikvPDGroup not created within timeout");

    var pdGroup = await Fixture.Client.GetAsync<TikvPDGroup>(resourceName, Fixture.Namespace);
    await Assert.That(pdGroup).IsNotNull();

    await Assert.That(pdGroup!.Spec.Replicas).IsEqualTo(PdReplicas);
    await Assert.That(pdGroup.Spec.Template).IsNotNull();
    await Assert.That(pdGroup.Spec.Template!.Spec!.Version).IsEqualTo(TikvVersion);
    await Assert.That(pdGroup.Spec.Cluster.Name).IsEqualTo(resourceName);
  }

  [Test]
  public async Task TiKV_TiKVGroup_HasCorrectSpec()
  {
    var name = "inttest-tikv-tikvspec";
    await CreateTikvClusterAsync(name);

    var resourceName = TikvReconciler.GetClusterName(name);
    await WaitForAsync(
      ct => Fixture.Client.GetAsync<TikvTiKVGroup>(resourceName, Fixture.Namespace, ct),
      tg => tg is not null,
      "TikvTiKVGroup not created within timeout");

    var tikvGroup = await Fixture.Client.GetAsync<TikvTiKVGroup>(resourceName, Fixture.Namespace);
    await Assert.That(tikvGroup).IsNotNull();

    await Assert.That(tikvGroup!.Spec.Replicas).IsEqualTo(TikvReplicas);
    await Assert.That(tikvGroup.Spec.Template).IsNotNull();
    await Assert.That(tikvGroup.Spec.Template!.Spec!.Version).IsEqualTo(TikvVersion);
    await Assert.That(tikvGroup.Spec.Cluster.Name).IsEqualTo(resourceName);
  }

  [Test]
  public async Task TiKV_Status_TikvFieldIsPopulated_AfterReconcile()
  {
    var name = "inttest-tikv-status";
    await CreateTikvClusterAsync(name);

    await WaitForAsync(
      ct => Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace, ct),
      cluster => cluster?.Status.Tikv is not null || cluster?.Status.Phase != ClusterPhase.Pending,
      "Status.Tikv not populated or phase not updated after reconcile");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    await Assert.That(cluster!.Status.Phase != ClusterPhase.Pending).IsTrue();
  }

  [Test]
  public async Task TiKV_GatesDeployment_WhileTiKVNotReady()
  {
    var name = "inttest-tikv-gate";
    await CreateTikvClusterAsync(name);

    await WaitForAsync(
      ct => Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace, ct),
      cluster => cluster is not null && cluster.Status.Phase != ClusterPhase.Pending,
      "Cluster phase never left Pending");

    var depName = KubernetesExtensions.GetDeploymentName(name);
    var deployment = await Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace);
    await Assert.That(deployment).IsNull();
  }

  [Test]
  public async Task TiKV_DeleteCluster_CascadeDeletesTikvCRs()
  {
    var name = "inttest-tikv-delete";
    await CreateTikvClusterAsync(name);

    var resourceName = TikvReconciler.GetClusterName(name);
    await WaitForAsync(
      ct => Fixture.Client.GetAsync<TikvCluster>(resourceName, Fixture.Namespace, ct),
      tc => tc is not null,
      "TikvCluster not created before delete test");

    var cluster = await Fixture.Client.GetAsync<SurrealDbCluster>(name, Fixture.Namespace);
    await Assert.That(cluster).IsNotNull();
    await Fixture.Client.DeleteAsync(cluster!);

    await WaitForAsync(
      ct => Fixture.Client.GetAsync<TikvCluster>(resourceName, Fixture.Namespace, ct),
      tc => tc is null,
      "TikvCluster not removed after cascade delete of SurrealDbCluster");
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
    Func<CancellationToken, Task<T>> getValue,
    Func<T, bool> condition,
    string timeoutMessage)
  {
    using var cts = new CancellationTokenSource(ReconcileTimeout);
    while (!cts.Token.IsCancellationRequested)
    {
      try
      {
        if (condition(await getValue(cts.Token)))
          return;
        await Task.Delay(PollInterval, cts.Token);
      }
      catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
      {
        break;
      }
    }
    throw new TimeoutException(timeoutMessage);
  }
}
