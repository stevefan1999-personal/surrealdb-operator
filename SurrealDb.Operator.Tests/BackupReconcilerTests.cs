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

public class BackupReconcilerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();

  private static SurrealDbCluster MakeCluster(
    string name = "test",
    string ns = "default",
    StorageBackend backend = StorageBackend.RocksDb,
    SurrealDbCluster.BackupSpec? backup = null,
    SurrealDbCluster.TikvSpec? tikv = null)
    => new()
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns, Uid = "uid-1234" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Storage = new SurrealDbCluster.StorageSpec { Backend = backend, Tikv = tikv },
        Backup = backup,
      },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };

  private static HttpOperationException NotFoundException() =>
    new() { Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.NotFound), "") };

  // Most tests need ListAsync to succeed so SyncBackupStatusAsync doesn't throw.
  private void SetupListReplicationSourcesEmpty() =>
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
    .Returns(new List<ReplicationSource>());

  [Test]
  public async Task ReconcileBackupAsync_CreatesReplicationSource_WithCorrectRepositoryField()
  {
    // Repository must come from RepositorySecretRef.Name, not a "RepoSecretRef" field.
    var cluster = MakeCluster(backup: new SurrealDbCluster.BackupSpec
    {
      Enabled = true,
      RepositorySecretRef = new SurrealDbCluster.SecretKeyRef { Name = "my-restic-secret" },
    });
    _client.GetAsync<ReplicationSource>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((ReplicationSource?)null);
    SetupListReplicationSourcesEmpty();

    await BackupReconciler.ReconcileBackupAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<ReplicationSource>(rs => rs.Spec.Restic!.Repository == "my-restic-secret"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileBackupAsync_MapsScheduleAndRetainPolicy()
  {
    var cluster = MakeCluster(backup: new SurrealDbCluster.BackupSpec
    {
      Enabled = true,
      Schedule = "0 3 * * *",
      RepositorySecretRef = new SurrealDbCluster.SecretKeyRef { Name = "repo" },
      PruneIntervalDays = 7,
      Retain = new SurrealDbCluster.RetentionSpec
      {
        Hourly = 12,
        Daily = 7,
        Weekly = 4,
        Monthly = 3,
        Yearly = 2,
      },
    });
    _client.GetAsync<ReplicationSource>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((ReplicationSource?)null);
    SetupListReplicationSourcesEmpty();

    await BackupReconciler.ReconcileBackupAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<ReplicationSource>(rs =>
        rs.Spec.Trigger!.Schedule == "0 3 * * *" &&
        rs.Spec.Restic!.PruneIntervalDays == 7 &&
        rs.Spec.Restic.Retain!.Hourly == 12 &&
        rs.Spec.Restic.Retain.Daily == 7 &&
        rs.Spec.Restic.Retain.Weekly == 4 &&
        rs.Spec.Restic.Retain.Monthly == 3 &&
        rs.Spec.Restic.Retain.Yearly == 2),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileBackupAsync_DoesNotCreateReplicationSource_WhenBackupDisabled()
  {
    var cluster = MakeCluster(backup: new SurrealDbCluster.BackupSpec { Enabled = false });
    // CleanupReplicationSourcesAsync calls ListAsync; return empty to avoid deletes.
    SetupListReplicationSourcesEmpty();

    await BackupReconciler.ReconcileBackupAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(Arg.Any<ReplicationSource>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileBackupAsync_SetsBackupHealthyFalse_WithVolSyncNotInstalledReason_WhenCrdsMissing()
  {
    var cluster = MakeCluster(backend: StorageBackend.RocksDb, backup: new SurrealDbCluster.BackupSpec
    {
      Enabled = true,
      RepositorySecretRef = new SurrealDbCluster.SecretKeyRef { Name = "repo" },
    });
    // VolSync not installed: both GetAsync and ListAsync return 404.
    _client.GetAsync<ReplicationSource>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Throws(NotFoundException());
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
    .Throws(NotFoundException());

    await BackupReconciler.ReconcileBackupAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    var condition = cluster.Status.Conditions!.Single(c => c.Type == "BackupHealthy");
    await Assert.That(condition.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("VolSyncNotInstalled");
  }

  [Test]
  public async Task ReconcileBackupAsync_DoesNotCreateReplicationSource_WhenMemoryBackend()
  {
    // Memory backend has no PVCs — SourcePvcNames returns empty, nothing to back up.
    var cluster = MakeCluster(
      backend: StorageBackend.Memory,
      backup: new SurrealDbCluster.BackupSpec
      {
        Enabled = true,
        RepositorySecretRef = new SurrealDbCluster.SecretKeyRef { Name = "repo" },
      });
    SetupListReplicationSourcesEmpty();

    await BackupReconciler.ReconcileBackupAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(Arg.Any<ReplicationSource>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileBackupAsync_TargetsTikvPvcs_WhenTikvBackend()
  {
    // TiDB Operator names TiKV PVCs as storage-{tidbClusterName}-tikv-{i}
    // tidbClusterName = GetTidbClusterName("test") = "test-tikv"
    var cluster = MakeCluster(
      backend: StorageBackend.TiKV,
      backup: new SurrealDbCluster.BackupSpec
      {
        Enabled = true,
        RepositorySecretRef = new SurrealDbCluster.SecretKeyRef { Name = "repo" },
      },
      tikv: new SurrealDbCluster.TikvSpec { TikvReplicas = 2 });
    _client.GetAsync<ReplicationSource>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((ReplicationSource?)null);
    SetupListReplicationSourcesEmpty();

    await BackupReconciler.ReconcileBackupAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<ReplicationSource>(rs => rs.Spec.SourcePVC == "storage-test-tikv-tikv-0"),
      Arg.Any<CancellationToken>());
    await _client.Received().CreateAsync(
      Arg.Is<ReplicationSource>(rs => rs.Spec.SourcePVC == "storage-test-tikv-tikv-1"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileBackupAsync_TargetsDataPvc_WhenRocksDbBackend()
  {
    var cluster = MakeCluster(
      name: "mydb",
      backend: StorageBackend.RocksDb,
      backup: new SurrealDbCluster.BackupSpec
      {
        Enabled = true,
        RepositorySecretRef = new SurrealDbCluster.SecretKeyRef { Name = "repo" },
      });
    _client.GetAsync<ReplicationSource>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((ReplicationSource?)null);
    SetupListReplicationSourcesEmpty();

    await BackupReconciler.ReconcileBackupAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<ReplicationSource>(rs => rs.Spec.SourcePVC == "mydb-data"),
      Arg.Any<CancellationToken>());
  }
}
