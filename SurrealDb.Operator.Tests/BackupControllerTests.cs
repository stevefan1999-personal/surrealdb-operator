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
using SurrealDb.Operator.Controllers;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests;

public class BackupControllerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private readonly BackupController _controller;

  public BackupControllerTests()
  {
    _controller = new BackupController(
      _client,
      NullLogger<BackupController>.Instance);
  }

  private static Backup MakeBackup(
    string name = "test-backup",
    string ns = "default",
    string clusterName = "my-cluster",
    string destName = "my-dest",
    BackupPhase phase = BackupPhase.Waiting,
    DateTime? startedAt = null,
    DateTime? expiresAt = null)
    => new()
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Backup",
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Uid = "backup-uid-1234",
      },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = clusterName },
        DestinationRef = new Backup.ResourceRef { Name = destName },
        ExpiresAt = expiresAt,
      },
      Status = new Backup.BackupStatus
      {
        Phase = phase,
        StartedAt = startedAt,
      },
    };

  private static SurrealDbCluster MakeCluster(
    string name = "my-cluster",
    string ns = "default",
    StorageBackend backend = StorageBackend.RocksDb,
    int tikvReplicas = 3)
    => new()
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns, Uid = "cluster-uid" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Surrealdb = new SurrealDbCluster.SurrealDbSpec { Replicas = 1 },
        Storage = new SurrealDbCluster.StorageSpec
        {
          Backend = backend,
          Tikv = backend == StorageBackend.TiKV
            ? new SurrealDbCluster.TikvSpec { TikvReplicas = tikvReplicas }
            : null,
        },
      },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };

  private static BackupDestination MakeReadyDestination(string name = "my-dest", string ns = "default")
    => new()
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Restic,
        Restic = new BackupDestination.ResticDestinationSpec
        {
          RepositorySecretRef = new BackupDestination.SecretRef { Name = "restic-secret" },
        },
      },
      Status = new BackupDestination.BackupDestinationStatus { Ready = true },
    };

  private static HttpOperationException NotFoundException() =>
    new() { Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.NotFound), "") };

  private void SetupWaitingHappyPath(SurrealDbCluster cluster, BackupDestination destination)
  {
    _client.GetAsync<BackupDestination>(
      destination.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(destination);
    _client.GetAsync<SurrealDbCluster>(
      cluster.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(cluster);
    _client.GetAsync<ReplicationSource>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((ReplicationSource?)null);
    var depName = KubernetesExtensions.GetDeploymentName(cluster.Metadata.Name);
    _client.GetAsync<V1Deployment>(depName, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Deployment
      {
        Metadata = new V1ObjectMeta { Name = depName },
        Spec = new V1DeploymentSpec { Replicas = 1 },
      });
  }

  // ─── Waiting phase ────────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_Waiting_FailsWithMessage_WhenDestinationNotFound()
  {
    var backup = MakeBackup();
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((BackupDestination?)null);

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.Failed);
    await Assert.That(backup.Status.Message!).Contains("not found");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_RequeuesShort_WhenDestinationNotReady()
  {
    var backup = MakeBackup();
    var dest = MakeReadyDestination();
    dest.Status.Ready = false;
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(dest);

    var result = await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.Waiting);
  }

  [Test]
  public async Task ReconcileAsync_Waiting_FailsWithMessage_WhenMemoryBackend()
  {
    var backup = MakeBackup(clusterName: "mem-cluster");
    var cluster = MakeCluster(name: "mem-cluster", backend: StorageBackend.Memory);
    var destination = MakeReadyDestination();
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(destination);
    _client.GetAsync<SurrealDbCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(cluster);

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.Failed);
    await Assert.That(backup.Status.Message!).Contains("memory");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_CreatesReplicationSource_WithRocksDbDataPvc()
  {
    var backup = MakeBackup(clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<ReplicationSource>(rs => rs.Spec.SourcePVC == "my-cluster-data"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_Waiting_ScalesDeploymentToZero_WhenRocksDbBackend()
  {
    var backup = MakeBackup(clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await _client.Received().UpdateAsync(
      Arg.Is<V1Deployment>(d => d.Spec.Replicas == 0),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_Waiting_CreatesPerPvcReplicationSources_WhenTikvBackend()
  {
    var backup = MakeBackup(clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.TiKV, tikvReplicas: 2);
    var destination = MakeReadyDestination();
    _client.GetAsync<BackupDestination>(
      destination.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(destination);
    _client.GetAsync<SurrealDbCluster>(
      cluster.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(cluster);
    _client.GetAsync<ReplicationSource>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((ReplicationSource?)null);
    // TiKV PVCs are discovered by label selector (TiDB Operator v2 uses random pod suffixes)
    _client.ListAsync<V1PersistentVolumeClaim>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<V1PersistentVolumeClaim>
      {
        new() { Metadata = new V1ObjectMeta { Name = "storage-my-cluster-tikv-tikv-0" } },
        new() { Metadata = new V1ObjectMeta { Name = "storage-my-cluster-tikv-tikv-1" } },
      });

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<ReplicationSource>(rs => rs.Spec.SourcePVC == "storage-my-cluster-tikv-tikv-0"),
      Arg.Any<CancellationToken>());
    await _client.Received().CreateAsync(
      Arg.Is<ReplicationSource>(rs => rs.Spec.SourcePVC == "storage-my-cluster-tikv-tikv-1"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_Waiting_DoesNotFreezeDeployment_WhenTikvBackend()
  {
    var backup = MakeBackup(clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.TiKV, tikvReplicas: 1);
    var destination = MakeReadyDestination();
    _client.GetAsync<BackupDestination>(
      destination.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(destination);
    _client.GetAsync<SurrealDbCluster>(
      cluster.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(cluster);
    _client.GetAsync<ReplicationSource>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((ReplicationSource?)null);

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await _client.DidNotReceive().UpdateAsync(Arg.Any<V1Deployment>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_Waiting_FailsWithVolSyncMessage_WhenReplicationSourceCrdsMissing()
  {
    var backup = MakeBackup(clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    _client.GetAsync<BackupDestination>(
      destination.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(destination);
    _client.GetAsync<SurrealDbCluster>(
      cluster.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(cluster);
    _client.GetAsync<V1Deployment>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Deployment
      {
        Metadata = new V1ObjectMeta { Name = "my-cluster-surrealdb" },
        Spec = new V1DeploymentSpec { Replicas = 1 },
      });
    _client.GetAsync<ReplicationSource>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Throws(NotFoundException());

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.Failed);
    await Assert.That(backup.Status.Message!).Contains("VolSync");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_SetsManualTriggerToken_ToBackupName()
  {
    var backup = MakeBackup(name: "my-backup", clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<ReplicationSource>(rs => rs.Spec.Trigger!.Manual == "my-backup"),
      Arg.Any<CancellationToken>());
  }

  // ─── InProgress phase ─────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_InProgress_TransitionsToActive_WhenAllReplicationSourcesComplete()
  {
    var backup = MakeBackup(phase: BackupPhase.InProgress, startedAt: DateTime.UtcNow.AddMinutes(-5));
    var rs = new ReplicationSource
    {
      Metadata = new V1ObjectMeta { Name = "test-backup" },
      Status = new ReplicationSource.ReplicationSourceStatus { LastManualSync = "test-backup" },
    };
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<ReplicationSource> { rs });
    _client.GetAsync<SurrealDbCluster>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.Active);
    await Assert.That(backup.Status.CompletedAt).IsNotNull();
  }

  [Test]
  public async Task ReconcileAsync_InProgress_RequeuesShort_WhenReplicationSourcesIncomplete()
  {
    var backup = MakeBackup(phase: BackupPhase.InProgress, startedAt: DateTime.UtcNow.AddMinutes(-5));
    var rs = new ReplicationSource
    {
      Metadata = new V1ObjectMeta { Name = "test-backup" },
      Status = new ReplicationSource.ReplicationSourceStatus { LastManualSync = "different-token" },
    };
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<ReplicationSource> { rs });

    var result = await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.InProgress);
    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
  }

  [Test]
  public async Task ReconcileAsync_InProgress_RequeuesShort_WhenNoReplicationSourcesYet()
  {
    var backup = MakeBackup(phase: BackupPhase.InProgress, startedAt: DateTime.UtcNow.AddMinutes(-1));
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<ReplicationSource>());

    var result = await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
  }

  [Test]
  public async Task ReconcileAsync_InProgress_FailsWithTimeoutMessage_WhenExceedsSixtyMinutes()
  {
    var backup = MakeBackup(phase: BackupPhase.InProgress,
      startedAt: DateTime.UtcNow.AddHours(-2));
    _client.GetAsync<SurrealDbCluster>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.Failed);
    await Assert.That(backup.Status.Message!).Contains("timed out");
  }

  // ─── Active phase ─────────────────────────────────────────────────────────

  private void SetupVerifiedReplicationSource(string backupName)
  {
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<ReplicationSource>
      {
        new()
        {
          Metadata = new V1ObjectMeta { Name = backupName },
          Status = new ReplicationSource.ReplicationSourceStatus { LastManualSync = backupName },
        },
      });
  }

  [Test]
  public async Task ReconcileAsync_Active_TransitionsToExpired_WhenExpiresAtInPast()
  {
    var backup = MakeBackup(phase: BackupPhase.Active, expiresAt: DateTime.UtcNow.AddHours(-1));

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.Expired);
  }

  [Test]
  public async Task ReconcileAsync_Active_StaysActive_WhenExpiresAtInFuture()
  {
    var backup = MakeBackup(name: "test-backup", phase: BackupPhase.Active, expiresAt: DateTime.UtcNow.AddDays(7));
    SetupVerifiedReplicationSource("test-backup");

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.Active);
  }

  [Test]
  public async Task ReconcileAsync_Active_StaysActive_WhenNoExpiresAt()
  {
    var backup = MakeBackup(name: "test-backup", phase: BackupPhase.Active, expiresAt: null);
    SetupVerifiedReplicationSource("test-backup");

    await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(backup.Status.Phase).IsEqualTo(BackupPhase.Active);
  }

  [Test]
  public async Task ReconcileAsync_Active_RequeuesAfterFiveMinutes()
  {
    var backup = MakeBackup(name: "test-backup", phase: BackupPhase.Active);
    SetupVerifiedReplicationSource("test-backup");

    var result = await _controller.ReconcileAsync(backup, CancellationToken.None);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(5));
  }

  [Test]
  public async Task DeletedAsync_ReturnsSuccess()
  {
    var backup = MakeBackup();
    var result = await _controller.DeletedAsync(backup, CancellationToken.None);
    await Assert.That(result).IsNotNull();
  }
}
