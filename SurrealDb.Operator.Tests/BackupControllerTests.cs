using System.Net;
using System.Net.Http;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using KubeOps.Abstractions.Reconciliation;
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
  private readonly ICustomObjectsOperations _customObjects = Substitute.For<ICustomObjectsOperations>();
  private readonly BackupController _controller;

  public BackupControllerTests()
  {
    _controller = new BackupController(
      _client,
      _customObjects,
      NullLogger<BackupController>.Instance);
  }

  private sealed class RawJsonObject(string json)
  {
    public override string ToString() => json;
  }

  private static Backup MakeBackup(
    string name = "test-backup",
    string ns = "default",
    string clusterName = "my-cluster",
    string destName = "my-dest",
    bool synchronizing = false,
    bool complete = false,
    bool failed = false,
    bool expired = false,
    DateTime? startedAt = null,
    DateTime? expiresAt = null)
  {
    var backup = new Backup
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
        StartedAt = startedAt,
      },
    };
    if (synchronizing) SetCondition(backup, Backup.ConditionType.Synchronizing, "True", "BackupStarted", "Backup is in progress");
    if (complete)      SetCondition(backup, Backup.ConditionType.Complete,      "True", "BackupComplete", "Backup completed successfully");
    if (failed)        SetCondition(backup, Backup.ConditionType.Failed,        "True", "BackupFailed", "error");
    if (expired)       SetCondition(backup, Backup.ConditionType.Expired,       "True", "BackupExpired", "Backup has expired");
    return backup;
  }

  private static bool HasCondition(Backup backup, string type, string status) =>
    backup.Status.Conditions?.Any(c => c.Type == type && c.Status == status) == true;

  private static void SetCondition(Backup backup, string type, string status, string reason, string message)
  {
    backup.Status.Conditions ??= [];
    var idx = backup.Status.Conditions.FindIndex(c => c.Type == type);
    var condition = new V1Condition
    {
      Type = type, Status = status, Reason = reason, Message = message,
      LastTransitionTime = DateTime.UtcNow,
    };
    if (idx >= 0) backup.Status.Conditions[idx] = condition;
    else backup.Status.Conditions.Add(condition);
  }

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

  private static Task<HttpOperationResponse<object>> RawResponseAsync(object? body = null) =>
    Task.FromResult(new HttpOperationResponse<object> { Body = body ?? new object() });

  private void SetupRawApiFor(Backup backup)
  {
    var ns = backup.Metadata.NamespaceProperty ?? "default";
    _customObjects.GetNamespacedCustomObjectWithHttpMessagesAsync(
      "surrealdb.io",
      "v1alpha1",
      ns,
      "backups",
      backup.Metadata.Name,
      Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawResponseAsync(new RawJsonObject(JsonSerializer.Serialize(new
      {
        status = new
        {
          conditions = backup.Status.Conditions,
        },
      }))));

    _customObjects.PatchNamespacedCustomObjectStatusWithHttpMessagesAsync(
      Arg.Any<object>(),
      "surrealdb.io",
      "v1alpha1",
      ns,
      "backups",
      backup.Metadata.Name,
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<bool?>(),
      Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawResponseAsync());

    _customObjects.PatchNamespacedCustomObjectWithHttpMessagesAsync(
      Arg.Any<object>(),
      "volsync.backube",
      "v1alpha1",
      ns,
      "replicationsources",
      Arg.Any<string>(),
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<bool?>(),
      Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawResponseAsync());
  }

  private Task<ReconciliationResult<Backup>> ReconcileAsync(Backup backup)
  {
    SetupRawApiFor(backup);
    return _controller.ReconcileAsync(backup, CancellationToken.None);
  }

  private static bool IsMergePatch(object body, string expectedJson)
  {
    var patch = body as V1Patch;
    return patch?.Type == V1Patch.PatchType.MergePatch &&
           patch.Content as string == expectedJson;
  }

  private static string CreateResticPatchJson(string? manualTrigger = null) =>
    manualTrigger == null
      ? """{"spec":{"restic":{"copyMethod":"Direct"}}}"""
      : $"{{\"spec\":{{\"restic\":{{\"copyMethod\":\"Direct\"}},\"trigger\":{{\"manual\":\"{manualTrigger}\"}}}}}}";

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

  // ─── Waiting state ────────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_Waiting_FailsWithMessage_WhenDestinationNotFound()
  {
    var backup = MakeBackup();
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((BackupDestination?)null);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Failed, "True")).IsTrue();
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

    var result = await ReconcileAsync(backup);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(HasCondition(backup, Backup.ConditionType.Failed, "True")).IsFalse();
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

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(backup.Status.Message!).Contains("memory");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_CreatesReplicationSource_WithRocksDbDataPvc()
  {
    var backup = MakeBackup(clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);

    await ReconcileAsync(backup);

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

    await ReconcileAsync(backup);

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

    await ReconcileAsync(backup);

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

    await ReconcileAsync(backup);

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

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(backup.Status.Message!).Contains("VolSync");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_SetsManualTriggerToken_ToBackupName()
  {
    var backup = MakeBackup(name: "my-backup", clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);

    await ReconcileAsync(backup);

    await _customObjects.Received().PatchNamespacedCustomObjectWithHttpMessagesAsync(
      Arg.Is<object>(body => IsMergePatch(body, CreateResticPatchJson("my-backup"))),
      "volsync.backube",
      "v1alpha1",
      "default",
      "replicationsources",
      "my-backup",
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<bool?>(),
      Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_Waiting_PatchesCopyMethod_WithRawMergePatch()
  {
    var backup = MakeBackup(name: "my-backup", clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);

    await ReconcileAsync(backup);

    await _customObjects.Received().PatchNamespacedCustomObjectWithHttpMessagesAsync(
      Arg.Is<object>(body => IsMergePatch(body, CreateResticPatchJson("my-backup"))),
      "volsync.backube",
      "v1alpha1",
      "default",
      "replicationsources",
      "my-backup",
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<bool?>(),
      Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_Waiting_PatchesCopyMethod_WhenReplicationSourceAlreadyMatchesTrigger()
  {
    var backup = MakeBackup(name: "my-backup", clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);
    _client.GetAsync<ReplicationSource>(
      "my-backup", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new ReplicationSource
      {
        Metadata = new V1ObjectMeta { Name = "my-backup" },
        Spec = new ReplicationSource.ReplicationSourceSpec
        {
          Trigger = new ReplicationSource.TriggerSpec { Manual = "my-backup" },
        },
      });

    await ReconcileAsync(backup);

    await _client.DidNotReceive().UpdateAsync(Arg.Any<ReplicationSource>(), Arg.Any<CancellationToken>());
    await _customObjects.Received().PatchNamespacedCustomObjectWithHttpMessagesAsync(
      Arg.Is<object>(body => IsMergePatch(body, CreateResticPatchJson())),
      "volsync.backube",
      "v1alpha1",
      "default",
      "replicationsources",
      "my-backup",
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<bool?>(),
      Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(),
      Arg.Any<CancellationToken>());
  }

  // ─── Synchronizing state ──────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_Synchronizing_TransitionsToComplete_WhenAllReplicationSourcesComplete()
  {
    var backup = MakeBackup(synchronizing: true, startedAt: DateTime.UtcNow.AddMinutes(-5));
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

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Complete, "True")).IsTrue();
    await Assert.That(backup.Status.CompletedAt).IsNotNull();
  }

  [Test]
  public async Task ReconcileAsync_Synchronizing_RequeuesShort_WhenReplicationSourcesIncomplete()
  {
    var backup = MakeBackup(synchronizing: true, startedAt: DateTime.UtcNow.AddMinutes(-5));
    var rs = new ReplicationSource
    {
      Metadata = new V1ObjectMeta { Name = "test-backup" },
      Status = new ReplicationSource.ReplicationSourceStatus { LastManualSync = "different-token" },
    };
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<ReplicationSource> { rs });

    var result = await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Complete, "True")).IsFalse();
    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
  }

  [Test]
  public async Task ReconcileAsync_Synchronizing_RequeuesShort_WhenNoReplicationSourcesYet()
  {
    var backup = MakeBackup(synchronizing: true, startedAt: DateTime.UtcNow.AddMinutes(-1));
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<ReplicationSource>());

    var result = await ReconcileAsync(backup);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
  }

  [Test]
  public async Task ReconcileAsync_Synchronizing_FailsWithTimeoutMessage_WhenExceedsSixtyMinutes()
  {
    var backup = MakeBackup(synchronizing: true, startedAt: DateTime.UtcNow.AddHours(-2));
    _client.GetAsync<SurrealDbCluster>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(backup.Status.Message!).Contains("timed out");
  }

  [Test]
  public async Task ReconcileAsync_StartedWithoutSynchronizing_Completes_WhenReplicationSourcesAlreadyFinished()
  {
    var startedAt = DateTime.UtcNow.AddMinutes(-2);
    var backup = MakeBackup(startedAt: startedAt);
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

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Complete, "True")).IsTrue();
    await Assert.That(HasCondition(backup, Backup.ConditionType.Synchronizing, "False")).IsTrue();
    await Assert.That(backup.Status.StartedAt).IsEqualTo(startedAt);
    await Assert.That(backup.Status.CompletedAt).IsNotNull();
  }

  [Test]
  public async Task ReconcileAsync_StartedWithoutSynchronizing_RestoresSynchronizing_WhenReplicationSourcesStillRunning()
  {
    var startedAt = DateTime.UtcNow.AddMinutes(-2);
    var backup = MakeBackup(startedAt: startedAt);
    var rs = new ReplicationSource
    {
      Metadata = new V1ObjectMeta { Name = "test-backup" },
      Status = new ReplicationSource.ReplicationSourceStatus { LastManualSync = "different-token" },
    };
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<ReplicationSource> { rs });

    var result = await ReconcileAsync(backup);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(HasCondition(backup, Backup.ConditionType.Synchronizing, "True")).IsTrue();
    await Assert.That(backup.Status.StartedAt).IsEqualTo(startedAt);
    await Assert.That(backup.Status.Message).IsEqualTo("Backup in progress");
  }

  [Test]
  public async Task ReconcileAsync_StartedWithoutSynchronizing_ReusesOriginalStartTime_WhenRecreatingReplicationSource()
  {
    var startedAt = DateTime.UtcNow.AddMinutes(-2);
    var backup = MakeBackup(startedAt: startedAt, clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);
    _client.ListAsync<ReplicationSource>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<ReplicationSource>());

    await ReconcileAsync(backup);

    await Assert.That(backup.Status.StartedAt).IsEqualTo(startedAt);
    await Assert.That(HasCondition(backup, Backup.ConditionType.Synchronizing, "True")).IsTrue();
    await _customObjects.Received().PatchNamespacedCustomObjectWithHttpMessagesAsync(
      Arg.Is<object>(body => IsMergePatch(body, CreateResticPatchJson("test-backup"))),
      "volsync.backube",
      "v1alpha1",
      "default",
      "replicationsources",
      "test-backup",
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<string?>(),
      Arg.Any<bool?>(),
      Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(),
      Arg.Any<CancellationToken>());
  }

  // ─── Complete state ───────────────────────────────────────────────────────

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
  public async Task ReconcileAsync_Complete_TransitionsToExpired_WhenExpiresAtInPast()
  {
    var backup = MakeBackup(complete: true, expiresAt: DateTime.UtcNow.AddHours(-1));

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Expired, "True")).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_Complete_StaysComplete_WhenExpiresAtInFuture()
  {
    var backup = MakeBackup(name: "test-backup", complete: true, expiresAt: DateTime.UtcNow.AddDays(7));
    SetupVerifiedReplicationSource("test-backup");

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Complete, "True")).IsTrue();
    await Assert.That(HasCondition(backup, Backup.ConditionType.Expired, "True")).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_Complete_StaysComplete_WhenNoExpiresAt()
  {
    var backup = MakeBackup(name: "test-backup", complete: true, expiresAt: null);
    SetupVerifiedReplicationSource("test-backup");

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Complete, "True")).IsTrue();
    await Assert.That(HasCondition(backup, Backup.ConditionType.Expired, "True")).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_Complete_RequeuesAfterFiveMinutes()
  {
    var backup = MakeBackup(name: "test-backup", complete: true);
    SetupVerifiedReplicationSource("test-backup");

    var result = await ReconcileAsync(backup);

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
