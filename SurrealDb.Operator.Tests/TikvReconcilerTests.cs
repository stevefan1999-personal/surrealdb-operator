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

  // All three CRs return null (not yet created)
  private void SetupAllAbsent()
  {
    _client.GetAsync<TikvCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvCluster?)null);
    _client.GetAsync<TikvPDGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvPDGroup?)null);
    _client.GetAsync<TikvTiKVGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvTiKVGroup?)null);
  }

  // Ready = ReadyReplicas == desired Replicas
  private static TikvPDGroup MakeReadyPDGroup(string name, string ns, int replicas = 3) =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
      Spec = new TikvPDGroup.PDGroupSpec { Replicas = replicas },
      Status = new TikvPDGroup.PDGroupStatus { ReadyReplicas = replicas, Replicas = replicas },
    };

  private static TikvTiKVGroup MakeReadyTiKVGroup(string name, string ns, int replicas = 3) =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
      Spec = new TikvTiKVGroup.TiKVGroupSpec { Replicas = replicas },
      Status = new TikvTiKVGroup.TiKVGroupStatus { ReadyReplicas = replicas, Replicas = replicas },
    };

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsVersionFromTikvSpec()
  {
    var cluster = MakeCluster(configureTikv: t => t.Version = "v7.1.0");
    SetupAllAbsent();

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<TikvPDGroup>(t => t.Spec.Template!.Spec!.Version == "v7.1.0"),
      Arg.Any<CancellationToken>());
    await _client.Received().CreateAsync(
      Arg.Is<TikvTiKVGroup>(t => t.Spec.Template!.Spec!.Version == "v7.1.0"),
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
    SetupAllAbsent();

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<TikvPDGroup>(t => t.Spec.Replicas == 1),
      Arg.Any<CancellationToken>());
    await _client.Received().CreateAsync(
      Arg.Is<TikvTiKVGroup>(t => t.Spec.Replicas == 5),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsStorageVolumes()
  {
    var cluster = MakeCluster(configureTikv: t =>
    {
      t.PdStorage = new SurrealDbCluster.StorageVolumeSpec { Size = "2Gi" };
      t.TikvStorage = new SurrealDbCluster.StorageVolumeSpec { Size = "20Gi" };
    });
    SetupAllAbsent();

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    // Storage lives at VolumeSpec.Storage, not in Mounts
    await _client.Received().CreateAsync(
      Arg.Is<TikvPDGroup>(t => t.Spec.Template!.Spec!.Volumes![0].Storage == "2Gi"),
      Arg.Any<CancellationToken>());
    await _client.Received().CreateAsync(
      Arg.Is<TikvTiKVGroup>(t => t.Spec.Template!.Spec!.Volumes![0].Storage == "20Gi"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsClusterReference()
  {
    var cluster = MakeCluster(name: "mycluster");
    SetupAllAbsent();

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    var expectedName = TikvReconciler.GetClusterName("mycluster");
    await _client.Received().CreateAsync(
      Arg.Is<TikvPDGroup>(t => t.Spec.Cluster.Name == expectedName),
      Arg.Any<CancellationToken>());
    await _client.Received().CreateAsync(
      Arg.Is<TikvTiKVGroup>(t => t.Spec.Cluster.Name == expectedName),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_CreatesThreeCRs_WhenNoneExist()
  {
    var cluster = MakeCluster();
    SetupAllAbsent();

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received(1).CreateAsync(Arg.Any<TikvCluster>(), Arg.Any<CancellationToken>());
    await _client.Received(1).CreateAsync(Arg.Any<TikvPDGroup>(), Arg.Any<CancellationToken>());
    await _client.Received(1).CreateAsync(Arg.Any<TikvTiKVGroup>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_UpdatesPDGroup_WhenReplicasChange()
  {
    var cluster = MakeCluster(configureTikv: t => t.PdReplicas = 5);
    var existingPD = new TikvPDGroup
    {
      Metadata = new V1ObjectMeta { Name = "test-pd", NamespaceProperty = "default" },
      Spec = new TikvPDGroup.PDGroupSpec { Replicas = 3 },
      Status = new TikvPDGroup.PDGroupStatus { ReadyReplicas = 3, Replicas = 3 },
    };
    _client.GetAsync<TikvCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new TikvCluster { Metadata = new V1ObjectMeta { Name = "test-tikv" } });
    _client.GetAsync<TikvPDGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(existingPD, existingPD);
    _client.GetAsync<TikvTiKVGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvTiKVGroup?)null, (TikvTiKVGroup?)null);

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().UpdateAsync(
      Arg.Is<TikvPDGroup>(t => t.Spec.Replicas == 5),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_UpdatesTiKVGroup_WhenReplicasChange()
  {
    var cluster = MakeCluster(configureTikv: t => t.TikvReplicas = 5);
    var existingTiKV = new TikvTiKVGroup
    {
      Metadata = new V1ObjectMeta { Name = "test-tikv-group", NamespaceProperty = "default" },
      Spec = new TikvTiKVGroup.TiKVGroupSpec { Replicas = 3 },
      Status = new TikvTiKVGroup.TiKVGroupStatus { ReadyReplicas = 3, Replicas = 3 },
    };
    _client.GetAsync<TikvCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new TikvCluster { Metadata = new V1ObjectMeta { Name = "test-tikv" } });
    _client.GetAsync<TikvPDGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvPDGroup?)null, (TikvPDGroup?)null);
    _client.GetAsync<TikvTiKVGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(existingTiKV, existingTiKV);

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().UpdateAsync(
      Arg.Is<TikvTiKVGroup>(t => t.Spec.Replicas == 5),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsTiKVReadyFalse_WithTiDBOperatorNotFoundReason_WhenCrdsMissing()
  {
    var cluster = MakeCluster();
    _client.GetAsync<TikvCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Throws(NotFoundException());

    var result = await TikvReconciler.ReconcileTikvClusterAsync(
      _client, cluster, NullLogger.Instance, CancellationToken.None);

    await Assert.That(result.IsReady).IsEqualTo(false);
    var condition = cluster.Status.Conditions!.Single(c => c.Type == "TiKVReady");
    await Assert.That(condition.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("TiDBOperatorNotFound");
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsTiKVReadyTrue_WhenBothGroupsAreReady()
  {
    var cluster = MakeCluster();
    var readyPD = MakeReadyPDGroup("test-pd", "default");
    var readyTiKV = MakeReadyTiKVGroup("test-tikv-group", "default");
    _client.GetAsync<TikvCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new TikvCluster { Metadata = new V1ObjectMeta { Name = "test-tikv" } });
    // First call: reconcile (null → create); second call: status read → ready
    _client.GetAsync<TikvPDGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvPDGroup?)null, readyPD);
    _client.GetAsync<TikvTiKVGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvTiKVGroup?)null, readyTiKV);

    var result = await TikvReconciler.ReconcileTikvClusterAsync(
      _client, cluster, NullLogger.Instance, CancellationToken.None);

    await Assert.That(result.IsReady).IsEqualTo(true);
    var condition = cluster.Status.Conditions!.Single(c => c.Type == "TiKVReady");
    await Assert.That(condition.Status).IsEqualTo("True");
    await Assert.That(condition.Reason).IsEqualTo("TiKVReady");
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_SetsTiKVReadyFalse_WhenOnlyPDIsReady()
  {
    var cluster = MakeCluster();
    var readyPD = MakeReadyPDGroup("test-pd", "default");
    var notReadyTiKV = new TikvTiKVGroup
    {
      Metadata = new V1ObjectMeta { Name = "test-tikv-group" },
      Spec = new TikvTiKVGroup.TiKVGroupSpec { Replicas = 3 },
      Status = new TikvTiKVGroup.TiKVGroupStatus { ReadyReplicas = 0, Replicas = 3 },
    };
    _client.GetAsync<TikvCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new TikvCluster { Metadata = new V1ObjectMeta { Name = "test-tikv" } });
    _client.GetAsync<TikvPDGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(readyPD, readyPD);
    _client.GetAsync<TikvTiKVGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(notReadyTiKV, notReadyTiKV);

    var result = await TikvReconciler.ReconcileTikvClusterAsync(
      _client, cluster, NullLogger.Instance, CancellationToken.None);

    await Assert.That(result.IsReady).IsEqualTo(false);
    var condition = cluster.Status.Conditions!.Single(c => c.Type == "TiKVReady");
    await Assert.That(condition.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("TiKVNotReady");
  }

  [Test]
  public async Task ReconcileTikvClusterAsync_PropagatesReplicaCounts_WhenBothGroupsReady()
  {
    var cluster = MakeCluster(configureTikv: t =>
    {
      t.PdReplicas = 1;
      t.TikvReplicas = 3;
    });
    var readyPD = MakeReadyPDGroup("test-pd", "default", replicas: 1);
    var readyTiKV = MakeReadyTiKVGroup("test-tikv-group", "default", replicas: 3);
    _client.GetAsync<TikvCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvCluster?)null);
    _client.GetAsync<TikvPDGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvPDGroup?)null, readyPD);
    _client.GetAsync<TikvTiKVGroup>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((TikvTiKVGroup?)null, readyTiKV);

    await TikvReconciler.ReconcileTikvClusterAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await Assert.That(cluster.Status.Tikv!.PdReady).IsEqualTo(true);
    await Assert.That(cluster.Status.Tikv.TikvReady).IsEqualTo(true);
    await Assert.That(cluster.Status.Tikv.PdReplicas).IsEqualTo(1);
    await Assert.That(cluster.Status.Tikv.TikvReplicas).IsEqualTo(3);
  }
}
