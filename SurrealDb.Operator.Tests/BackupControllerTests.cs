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
  private readonly IKubernetes _kubernetes = Substitute.For<IKubernetes>();
  private readonly ICustomObjectsOperations _customObjects = Substitute.For<ICustomObjectsOperations>();
  private readonly BackupController _controller;

  public BackupControllerTests()
  {
    _kubernetes.CustomObjects.Returns(_customObjects);
    _controller = new BackupController(
      _client,
      _kubernetes,
      NullLogger<BackupController>.Instance);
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
    DateTime? expiresAt = null,
    string? veleroBackupName = null)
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
        VeleroBackupName = veleroBackupName,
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

  private static BackupDestination MakeReadyDestination(
    string name = "my-dest",
    string ns = "default",
    string bslName = "default-my-dest")
    => new()
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Provider = "aws",
        Bucket = "myjfs",
        CredentialSecretRef = new BackupDestination.CredentialRef { Name = "creds", Key = "cloud" },
      },
      Status = new BackupDestination.BackupDestinationStatus { Ready = true, BslName = bslName },
    };

  private static HttpOperationException NotFoundException() =>
    new() { Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.NotFound), "") };

  // Raw API returns: returns body as JsonDocument-parseable string representation.
  private static Task<object> RawObjectAsync(object body) => Task.FromResult(body);

  private string BuildExpectedVeleroBackupName(string ns, string backupName) =>
    BackupController.BuildVeleroBackupName(ns, backupName, "backup-uid-1234");

  /// <summary>
  /// Sets up the raw custom objects API so the controller can:
  /// 1. Re-fetch conditions (GetNamespacedCustomObjectAsync on surrealdb.io backups)
  /// 2. Commit status (PatchNamespacedCustomObjectStatusAsync on surrealdb.io backups)
  /// 3. Optionally: get Velero Backup status (GetNamespacedCustomObjectAsync on velero.io backups)
  /// </summary>
  private void SetupRawApiFor(Backup backup, string? veleroPhase = null)
  {
    var ns = backup.Metadata.NamespaceProperty ?? "default";

    // Return current conditions so ReconcileAsync works with them.
    _customObjects.GetNamespacedCustomObjectAsync(
      "surrealdb.io", "v1alpha1", ns, "backups", backup.Metadata.Name,
      Arg.Any<CancellationToken>())
      .Returns(_ =>
      {
        var conditionsJson = backup.Status.Conditions == null
          ? "null"
          : JsonSerializer.Serialize(backup.Status.Conditions.Select(c => new
          {
            type = c.Type,
            status = c.Status,
            reason = c.Reason,
            message = c.Message,
            lastTransitionTime = c.LastTransitionTime,
          }));
        return RawObjectAsync($"{{\"status\":{{\"conditions\":{conditionsJson}}}}}");
      });

    // Accept all status patch calls.
    _customObjects.PatchNamespacedCustomObjectStatusAsync(
      Arg.Any<object>(),
      "surrealdb.io", "v1alpha1", ns, "backups", backup.Metadata.Name,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync(new object()));

    if (veleroPhase != null && backup.Status.VeleroBackupName != null)
    {
      SetupVeleroBackupPhase(backup.Status.VeleroBackupName, veleroPhase);
    }
    else if (backup.Status.VeleroBackupName != null)
    {
      // Default: return the velero backup as missing (404).
      _customObjects.GetNamespacedCustomObjectAsync(
        "velero.io", "v1", "velero", "backups", backup.Status.VeleroBackupName,
        Arg.Any<CancellationToken>())
        .ThrowsAsync(NotFoundException());
    }
  }

  private void SetupVeleroBackupPhase(string veleroBackupName, string phase,
    string? failureReason = null, int? warnings = null, int? errors = null,
    DateTime? completionTimestamp = null, int? itemsBackedUp = null, int? totalItems = null)
  {
    var statusJson = JsonSerializer.Serialize(new
    {
      phase,
      failureReason,
      warnings,
      errors,
      completionTimestamp,
      progress = (itemsBackedUp.HasValue || totalItems.HasValue)
        ? new { itemsBackedUp, totalItems }
        : (object?)null,
    });
    _customObjects.GetNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "backups", veleroBackupName,
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync($"{{\"status\":{statusJson}}}"));
  }

  private void SetupWaitingHappyPath(SurrealDbCluster cluster, BackupDestination destination)
  {
    _client.GetAsync<BackupDestination>(
      destination.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(destination);
    _client.GetAsync<SurrealDbCluster>(
      cluster.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(cluster);
    var depName = KubernetesExtensions.GetDeploymentName(cluster.Metadata.Name);
    _client.GetAsync<V1Deployment>(depName, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Deployment
      {
        Metadata = new V1ObjectMeta { Name = depName },
        Spec = new V1DeploymentSpec { Replicas = 1 },
      });

    // Accept Velero backup creation.
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backups",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync(new object()));
  }

  private async Task<ReconciliationResult<Backup>> ReconcileAsync(Backup backup, string? veleroPhase = null)
  {
    SetupRawApiFor(backup, veleroPhase);
    // Accept UpdateAsync (finalizer add).
    _client.UpdateAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>())
      .Returns(backup);
    return await _controller.ReconcileAsync(backup, CancellationToken.None);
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
  public async Task ReconcileAsync_Waiting_RequeuesShort_WhenDestinationReadyButBslNameMissing()
  {
    var backup = MakeBackup();
    var dest = MakeReadyDestination(bslName: "");
    dest.Status.Ready = true;
    dest.Status.BslName = null;
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(dest);

    var result = await ReconcileAsync(backup);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
  }

  [Test]
  public async Task ReconcileAsync_Waiting_FailsWithMessage_WhenClusterNotFound()
  {
    var backup = MakeBackup(clusterName: "missing-cluster");
    var destination = MakeReadyDestination();
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(destination);
    _client.GetAsync<SurrealDbCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(backup.Status.Message!).Contains("not found");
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
    await Assert.That(backup.Status.Message!.ToLowerInvariant()).Contains("memory");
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
  public async Task ReconcileAsync_Waiting_DoesNotScaleDeployment_WhenTikvBackend()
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
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backups",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync(new object()));

    await ReconcileAsync(backup);

    await _client.DidNotReceive().UpdateAsync(Arg.Any<V1Deployment>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_Waiting_CreatesVeleroBackup_WithRocksDbLabelSelector()
  {
    var backup = MakeBackup(name: "my-backup", clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);

    await ReconcileAsync(backup);

    // Velero Backup must be created in the velero namespace via CreateNamespacedCustomObjectAsync.
    await _customObjects.Received().CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backups",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_Waiting_VeleroBackupBody_ContainsLabelSelector_ForRocksDb()
  {
    var backup = MakeBackup(name: "my-backup", clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);

    string? capturedJson = null;
    _customObjects.When(c => c.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backups",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>()))
      .Do(c => capturedJson = JsonSerializer.Serialize(c.Args()[0]));

    await ReconcileAsync(backup);

    await Assert.That(capturedJson).IsNotNull();
    await Assert.That(capturedJson!).Contains("labelSelector");
    await Assert.That(capturedJson!).Contains("my-cluster");
    await Assert.That(capturedJson!).DoesNotContain("orLabelSelectors");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_VeleroBackupBody_ContainsOrLabelSelectors_ForTikv()
  {
    var backup = MakeBackup(name: "my-backup", clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.TiKV, tikvReplicas: 1);
    var destination = MakeReadyDestination();
    _client.GetAsync<BackupDestination>(
      destination.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(destination);
    _client.GetAsync<SurrealDbCluster>(
      cluster.Metadata.Name, Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(cluster);
    string? capturedJson = null;
    _customObjects.When(c => c.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backups",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>()))
      .Do(c => capturedJson = JsonSerializer.Serialize(c.Args()[0]));
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backups",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync(new object()));

    await ReconcileAsync(backup);

    await Assert.That(capturedJson).IsNotNull();
    await Assert.That(capturedJson!).Contains("orLabelSelectors");
    // Must contain both the surrealdb app selector and the pingcap tikv selector.
    await Assert.That(capturedJson!).Contains("app.kubernetes.io/instance");
    await Assert.That(capturedJson!).Contains("pingcap.com/cluster");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_VeleroBackupBody_ContainsStorageLocation()
  {
    var backup = MakeBackup(name: "my-backup", clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination(bslName: "default-my-dest");
    SetupWaitingHappyPath(cluster, destination);

    string? capturedJson = null;
    _customObjects.When(c => c.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backups",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>()))
      .Do(c => capturedJson = JsonSerializer.Serialize(c.Args()[0]));

    await ReconcileAsync(backup);

    await Assert.That(capturedJson!).Contains("default-my-dest");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_SetsSynchronizingTrue_AndVeleroBackupName()
  {
    var backup = MakeBackup(name: "my-backup", clusterName: "my-cluster");
    var cluster = MakeCluster(name: "my-cluster", backend: StorageBackend.RocksDb);
    var destination = MakeReadyDestination();
    SetupWaitingHappyPath(cluster, destination);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Synchronizing, "True")).IsTrue();
    await Assert.That(backup.Status.VeleroBackupName).IsNotNull();
    await Assert.That(backup.Status.StartedAt).IsNotNull();
  }

  // ─── InProgress state ─────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_InProgress_StaysSynchronizing_WhenVeleroPhaseIsInProgress()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      synchronizing: true,
      startedAt: DateTime.UtcNow.AddMinutes(-5),
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.InProgress);

    var result = await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Complete, "True")).IsFalse();
    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
  }

  [Test]
  public async Task ReconcileAsync_InProgress_TransitionsToComplete_WhenVeleroPhaseIsCompleted()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      synchronizing: true,
      startedAt: DateTime.UtcNow.AddMinutes(-5),
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.Completed,
      completionTimestamp: DateTime.UtcNow);

    // CompleteBackupAsync fetches the cluster to unfreeze the deployment.
    _client.GetAsync<SurrealDbCluster>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Complete, "True")).IsTrue();
    await Assert.That(backup.Status.CompletedAt).IsNotNull();
  }

  [Test]
  public async Task ReconcileAsync_InProgress_SetsSynchronizingFalse_WhenVeleroPhaseIsCompleted()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      synchronizing: true,
      startedAt: DateTime.UtcNow.AddMinutes(-5),
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.Completed,
      completionTimestamp: DateTime.UtcNow);
    _client.GetAsync<SurrealDbCluster>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Synchronizing, "False")).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_InProgress_TransitionsToFailed_WhenVeleroPhaseIsFailed()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      synchronizing: true,
      startedAt: DateTime.UtcNow.AddMinutes(-5),
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.Failed,
      failureReason: "backup storage error");
    _client.GetAsync<SurrealDbCluster>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(backup.Status.Message!).Contains("Failed");
  }

  [Test]
  public async Task ReconcileAsync_InProgress_TransitionsToFailed_WhenVeleroPhaseIsPartiallyFailed()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      synchronizing: true,
      startedAt: DateTime.UtcNow.AddMinutes(-5),
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.PartiallyFailed);
    _client.GetAsync<SurrealDbCluster>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Failed, "True")).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_InProgress_FailsWithTimeout_WhenExceedsOneHour()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      synchronizing: true,
      startedAt: DateTime.UtcNow.AddHours(-2),
      veleroBackupName: veleroBackupName);
    // Velero backup still in progress.
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.InProgress);

    _client.GetAsync<SurrealDbCluster>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);

    // DeleteBackupRequest must be created on timeout.
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "deletebackuprequests",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync(new object()));

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(backup.Status.Message!.ToLowerInvariant()).Contains("timed out");
  }

  [Test]
  public async Task ReconcileAsync_InProgress_Timeout_FiresDeleteBackupRequest()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      synchronizing: true,
      startedAt: DateTime.UtcNow.AddHours(-2),
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.InProgress);
    _client.GetAsync<SurrealDbCluster>(
      Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((SurrealDbCluster?)null);
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "deletebackuprequests",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync(new object()));

    await ReconcileAsync(backup);

    await _customObjects.Received().CreateNamespacedCustomObjectAsync(
      Arg.Is<object>(body => JsonSerializer.Serialize(body).Contains(veleroBackupName)),
      "velero.io", "v1", "velero", "deletebackuprequests",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  // ─── Complete state ───────────────────────────────────────────────────────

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
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      name: "test-backup",
      complete: true,
      expiresAt: DateTime.UtcNow.AddDays(7),
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.Completed);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.Complete, "True")).IsTrue();
    await Assert.That(HasCondition(backup, Backup.ConditionType.Expired, "True")).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_Complete_RequeuesAfterFiveMinutes()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      name: "test-backup",
      complete: true,
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.Completed);

    var result = await ReconcileAsync(backup);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(5));
  }

  [Test]
  public async Task ReconcileAsync_Complete_SetsDataVerifiedTrue_WhenVeleroBackupStillExists()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      name: "test-backup",
      complete: true,
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.Completed);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.DataVerified, "True")).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_Complete_SetsDataVerifiedFalse_WhenVeleroBackupMissing()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      name: "test-backup",
      complete: true,
      veleroBackupName: veleroBackupName);
    // Velero Backup is gone.
    _customObjects.GetNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "backups", veleroBackupName,
      Arg.Any<CancellationToken>())
      .ThrowsAsync(NotFoundException());

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.DataVerified, "False")).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_Complete_SetsDataVerifiedFalse_WhenVeleroBackupNotCompleted()
  {
    var veleroBackupName = BuildExpectedVeleroBackupName("default", "test-backup");
    var backup = MakeBackup(
      name: "test-backup",
      complete: true,
      veleroBackupName: veleroBackupName);
    SetupVeleroBackupPhase(veleroBackupName, VeleroBackup.Phases.Failed);

    await ReconcileAsync(backup);

    await Assert.That(HasCondition(backup, Backup.ConditionType.DataVerified, "False")).IsTrue();
  }

  // ─── DeletedAsync ─────────────────────────────────────────────────────────

  [Test]
  public async Task DeletedAsync_FiresDeleteBackupRequest_WhenVeleroBackupNameSet()
  {
    var veleroBackupName = "velero-bak-abc123";
    var backup = MakeBackup(veleroBackupName: veleroBackupName);
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "deletebackuprequests",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync(new object()));

    await _controller.DeletedAsync(backup, CancellationToken.None);

    await _customObjects.Received().CreateNamespacedCustomObjectAsync(
      Arg.Is<object>(body => JsonSerializer.Serialize(body).Contains(veleroBackupName)),
      "velero.io", "v1", "velero", "deletebackuprequests",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task DeletedAsync_DoesNotFireDeleteBackupRequest_WhenNoVeleroBackupName()
  {
    var backup = MakeBackup();
    // No veleroBackupName set.

    var result = await _controller.DeletedAsync(backup, CancellationToken.None);

    await Assert.That(result).IsNotNull();
    await _customObjects.DidNotReceive().CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "deletebackuprequests",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  // ─── Terminal states ──────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_FailedState_RequeuesAfterFiveMinutes_WithoutCreatingVeleroBackup()
  {
    var backup = MakeBackup(failed: true);

    var result = await ReconcileAsync(backup);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(5));
    await _customObjects.DidNotReceive().CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backups",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_ExpiredState_RequeuesAfterFiveMinutes_WithoutCreatingVeleroBackup()
  {
    var backup = MakeBackup(expired: true);

    var result = await ReconcileAsync(backup);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(5));
    await _customObjects.DidNotReceive().CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backups",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }
}
