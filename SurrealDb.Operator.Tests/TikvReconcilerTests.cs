using System.Net;
using System.Net.Http;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests;

public class TikvReconcilerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();

  private static SurrealDbCluster MakeCluster(
    string name = "test",
    string ns = "default",
    Action<SurrealDbCluster.TikvSpec>? configureTikv = null)
  {
    var tikv = new SurrealDbCluster.TikvSpec();
    configureTikv?.Invoke(tikv);
    return new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns, Uid = "uid-1234" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Storage = new SurrealDbCluster.StorageSpec
        {
          Backend = StorageBackend.TiKV,
          Tikv = tikv,
        },
      },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };
  }

  private static HttpOperationException NotFoundException() =>
    new() { Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.NotFound), "") };

  private static TidbCluster MakeReadyTidbCluster(string name, string ns, int pdReplicas = 3, int tikvReplicas = 3) =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
      Spec = new TidbCluster.TidbClusterSpec
      {
        Version = "v8.5.0",
        Pd = new TidbCluster.PdSpec { Replicas = pdReplicas },
        Tikv = new TidbCluster.TikvSpec { Replicas = tikvReplicas },
      },
      Status = new TidbCluster.TidbClusterStatus { Ready = true },
    };

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsVersionFromTikvSpec()
  {
    var cluster = MakeCluster(configureTikv: t => t.Version = "v7.1.0");
    _client.GetAsync<TidbCluster>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((TidbCluster?)null);

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<TidbCluster>(t => t.Spec.Version == "v7.1.0"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsPdAndTikvReplicas()
  {
    var cluster = MakeCluster(configureTikv: t =>
    {
      t.PdReplicas = 1;
      t.TikvReplicas = 5;
    });
    _client.GetAsync<TidbCluster>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((TidbCluster?)null);

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<TidbCluster>(t => t.Spec.Pd!.Replicas == 1 && t.Spec.Tikv!.Replicas == 5),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsStorageRequests()
  {
    var cluster = MakeCluster(configureTikv: t =>
    {
      t.PdStorage = new SurrealDbCluster.StorageVolumeSpec { Size = "2Gi" };
      t.TikvStorage = new SurrealDbCluster.StorageVolumeSpec { Size = "20Gi" };
    });
    _client.GetAsync<TidbCluster>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((TidbCluster?)null);

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<TidbCluster>(t =>
        t.Spec.Pd!.Requests!.Storage == "2Gi" &&
        t.Spec.Tikv!.Requests!.Storage == "20Gi"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_CreatesTidbCluster_WhenNoneExists()
  {
    var cluster = MakeCluster();
    _client.GetAsync<TidbCluster>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((TidbCluster?)null);

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received(1).CreateAsync(Arg.Any<TidbCluster>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_UpdatesTidbCluster_WhenSpecChanges()
  {
    var cluster = MakeCluster(configureTikv: t => t.TikvReplicas = 5);
    // First GetAsync: existing cluster with stale replica count
    var existing = new TidbCluster
    {
      Metadata = new V1ObjectMeta { Name = "test-tikv", NamespaceProperty = "default" },
      Spec = new TidbCluster.TidbClusterSpec
      {
        Pd = new TidbCluster.PdSpec { Replicas = 3 },
        Tikv = new TidbCluster.TikvSpec { Replicas = 3 },
      },
      Status = new TidbCluster.TidbClusterStatus { Ready = true },
    };
    // Second GetAsync: post-update status read
    _client.GetAsync<TidbCluster>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns(existing, existing);

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().UpdateAsync(
      Arg.Is<TidbCluster>(t => t.Spec.Tikv!.Replicas == 5),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsTiKVReadyFalse_WithTiDBOperatorNotFoundReason_WhenCrdsMissing()
  {
    var cluster = MakeCluster();
    _client.GetAsync<TidbCluster>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Throws(NotFoundException());

    var result = await TikvReconciler.ReconcileTikvClusterAsync(
      _client, cluster, NullLogger.Instance, CancellationToken.None);

    await Assert.That(result.IsReady).IsEqualTo(false);
    var condition = cluster.Status.Conditions!.Single(c => c.Type == "TiKVReady");
    await Assert.That(condition.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("TiDBOperatorNotFound");
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsTiKVReadyTrue_WhenTiKVClusterIsReady()
  {
    var cluster = MakeCluster();
    var readyCluster = MakeReadyTidbCluster("test-tikv", "default");
    // First call: no existing → CreateAsync; second call: status read returns ready
    _client.GetAsync<TidbCluster>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((TidbCluster?)null, readyCluster);

    var result = await TikvReconciler.ReconcileTikvClusterAsync(
      _client, cluster, NullLogger.Instance, CancellationToken.None);

    await Assert.That(result.IsReady).IsEqualTo(true);
    var condition = cluster.Status.Conditions!.Single(c => c.Type == "TiKVReady");
    await Assert.That(condition.Status).IsEqualTo("True");
    await Assert.That(condition.Reason).IsEqualTo("TiKVReady");
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_PropagatesReplicaCounts_WhenTiKVReady()
  {
    var cluster = MakeCluster(configureTikv: t =>
    {
      t.PdReplicas = 1;
      t.TikvReplicas = 3;
    });
    var readyCluster = MakeReadyTidbCluster("test-tikv", "default", pdReplicas: 1, tikvReplicas: 3);
    _client.GetAsync<TidbCluster>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((TidbCluster?)null, readyCluster);

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await Assert.That(cluster.Status.Tikv!.PdReady).IsEqualTo(true);
    await Assert.That(cluster.Status.Tikv.TikvReady).IsEqualTo(true);
    await Assert.That(cluster.Status.Tikv.PdReplicas).IsEqualTo(1);
    await Assert.That(cluster.Status.Tikv.TikvReplicas).IsEqualTo(3);
  }
}
