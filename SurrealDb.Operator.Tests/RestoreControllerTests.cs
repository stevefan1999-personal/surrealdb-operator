using System.Net;
using System.Net.Http;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Controllers;

namespace SurrealDb.Operator.Tests;

public class RestoreControllerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private readonly IKubernetes _kubernetes = Substitute.For<IKubernetes>();
  private readonly ICustomObjectsOperations _customObjects = Substitute.For<ICustomObjectsOperations>();
  private readonly RestoreController _controller;

  public RestoreControllerTests()
  {
    _kubernetes.CustomObjects.Returns(_customObjects);
    _controller = new RestoreController(
      _client,
      _kubernetes,
      NullLogger<RestoreController>.Instance);
  }

  private static Restore MakeRestore(
    string name = "my-restore",
    string ns = "default",
    string backupRefName = "my-backup",
    Dictionary<string, string>? namespaceMapping = null,
    bool? restorePvs = null,
    string? veleroRestoreName = null,
    bool restoring = false,
    bool complete = false,
    bool failed = false)
  {
    var restore = new Restore
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Restore",
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Uid = "restore-uid-1234",
      },
      Spec = new Restore.RestoreSpec
      {
        BackupRef = new Backup.ResourceRef { Name = backupRefName },
        NamespaceMapping = namespaceMapping,
        RestorePVs = restorePvs,
      },
      Status = new Restore.RestoreStatus
      {
        VeleroRestoreName = veleroRestoreName,
      },
    };
    if (restoring) SetCondition(restore, Restore.ConditionType.Restoring, "True", "RestoreStarted", "In progress");
    if (complete)  SetCondition(restore, Restore.ConditionType.Complete,  "True", "RestoreComplete", "Done");
    if (failed)    SetCondition(restore, Restore.ConditionType.Failed,    "True", "RestoreFailed", "error");
    return restore;
  }

  private static Backup MakeCompleteBackup(
    string name = "my-backup",
    string ns = "default",
    string veleroBackupName = "velero-bak-abc123")
    => new()
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Backup",
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = "my-cluster" },
        DestinationRef = new Backup.ResourceRef { Name = "my-dest" },
      },
      Status = new Backup.BackupStatus
      {
        VeleroBackupName = veleroBackupName,
        Conditions =
        [
          new V1Condition
          {
            Type = Backup.ConditionType.Complete,
            Status = "True",
            Reason = "BackupComplete",
            Message = "Backup completed successfully",
            LastTransitionTime = DateTime.UtcNow,
          },
        ],
      },
    };

  private static void SetCondition(Restore restore, string type, string status, string reason, string message)
  {
    restore.Status.Conditions ??= [];
    var idx = restore.Status.Conditions.FindIndex(c => c.Type == type);
    var condition = new V1Condition
    {
      Type = type, Status = status, Reason = reason, Message = message,
      LastTransitionTime = DateTime.UtcNow,
    };
    if (idx >= 0) restore.Status.Conditions[idx] = condition;
    else restore.Status.Conditions.Add(condition);
  }

  private static bool HasCondition(Restore restore, string type, string status) =>
    restore.Status.Conditions?.Any(c => c.Type == type && c.Status == status) == true;

  private static HttpOperationException NotFoundException() =>
    new() { Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.NotFound), "") };

  private static Task<object> RawObjectAsync() => Task.FromResult<object>(new object());

  private void SetupRawApiFor(Restore restore, string? veleroPhase = null,
    string? veleroRestoreFailureReason = null)
  {
    var ns = restore.Metadata.NamespaceProperty ?? "default";

    // FetchConditionsAsync reads restore conditions from raw API.
    _customObjects.GetNamespacedCustomObjectAsync(
      "surrealdb.io", "v1alpha1", ns, "restores", restore.Metadata.Name,
      Arg.Any<CancellationToken>())
      .Returns(_ =>
      {
        var condJson = restore.Status.Conditions == null
          ? "null"
          : JsonSerializer.Serialize(restore.Status.Conditions.Select(c => new
          {
            type = c.Type,
            status = c.Status,
            reason = c.Reason,
            message = c.Message,
            lastTransitionTime = c.LastTransitionTime,
          }));
        return Task.FromResult<object>($"{{\"status\":{{\"conditions\":{condJson}}}}}");
      });

    // CommitStatusAsync patches status.
    _customObjects.PatchNamespacedCustomObjectStatusAsync(
      Arg.Any<object>(),
      "surrealdb.io", "v1alpha1", ns, "restores", restore.Metadata.Name,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    if (veleroPhase != null && restore.Status.VeleroRestoreName != null)
    {
      var statusJson = JsonSerializer.Serialize(new
      {
        phase = veleroPhase,
        failureReason = veleroRestoreFailureReason,
        completionTimestamp = veleroPhase == VeleroRestore.Phases.Completed
          ? (DateTime?)DateTime.UtcNow
          : null,
      });
      _customObjects.GetNamespacedCustomObjectAsync(
        "velero.io", "v1", "velero", "restores", restore.Status.VeleroRestoreName,
        Arg.Any<CancellationToken>())
        .Returns(_ => Task.FromResult<object>($"{{\"status\":{statusJson}}}"));
    }
    else if (restore.Status.VeleroRestoreName != null)
    {
      _customObjects.GetNamespacedCustomObjectAsync(
        "velero.io", "v1", "velero", "restores", restore.Status.VeleroRestoreName,
        Arg.Any<CancellationToken>())
        .ThrowsAsync(NotFoundException());
    }
  }

  private async Task ReconcileAsync(Restore restore, string? veleroPhase = null,
    string? veleroRestoreFailureReason = null)
  {
    SetupRawApiFor(restore, veleroPhase, veleroRestoreFailureReason);
    await _controller.ReconcileAsync(restore, CancellationToken.None);
  }

  // ─── Waiting state ────────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_Waiting_FailsWithMessage_WhenSourceBackupNotFound()
  {
    var restore = MakeRestore(backupRefName: "missing-backup");
    _client.GetAsync<Backup>("missing-backup", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((Backup?)null);

    await ReconcileAsync(restore);

    await Assert.That(HasCondition(restore, Restore.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(restore.Status.Message!).Contains("not found");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_FailsWithMessage_WhenSourceBackupHasNoVeleroBackupName()
  {
    var restore = MakeRestore();
    var backup = MakeCompleteBackup(veleroBackupName: "");
    backup.Status.VeleroBackupName = null;
    _client.GetAsync<Backup>("my-backup", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(backup);

    await ReconcileAsync(restore);

    await Assert.That(HasCondition(restore, Restore.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(restore.Status.Message!).Contains("no Velero Backup name");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_FailsWithMessage_WhenSourceBackupNotComplete()
  {
    var restore = MakeRestore();
    var backup = new Backup
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Backup",
      Metadata = new V1ObjectMeta { Name = "my-backup", NamespaceProperty = "default" },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = "my-cluster" },
        DestinationRef = new Backup.ResourceRef { Name = "my-dest" },
      },
      Status = new Backup.BackupStatus
      {
        VeleroBackupName = "velero-bak-abc123",
        // No Complete=True condition.
        Conditions =
        [
          new V1Condition
          {
            Type = Backup.ConditionType.Synchronizing,
            Status = "True",
            Reason = "BackupStarted",
            Message = "In progress",
            LastTransitionTime = DateTime.UtcNow,
          },
        ],
      },
    };
    _client.GetAsync<Backup>("my-backup", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(backup);

    await ReconcileAsync(restore);

    await Assert.That(HasCondition(restore, Restore.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(restore.Status.Message!.ToLowerInvariant()).Contains("not yet complete");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_CreatesVeleroRestore_WhenSourceBackupIsComplete()
  {
    var restore = MakeRestore();
    _client.GetAsync<Backup>("my-backup", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(MakeCompleteBackup(veleroBackupName: "velero-bak-abc123"));

    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "restores",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    await ReconcileAsync(restore);

    await _customObjects.Received().CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "restores",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_Waiting_VeleroRestoreBody_ContainsBackupName()
  {
    var restore = MakeRestore();
    _client.GetAsync<Backup>("my-backup", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(MakeCompleteBackup(veleroBackupName: "velero-bak-abc123"));

    string? capturedJson = null;
    _customObjects.When(c => c.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "restores",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>()))
      .Do(c => capturedJson = JsonSerializer.Serialize(c.Args()[0]));
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "restores",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    await ReconcileAsync(restore);

    await Assert.That(capturedJson).IsNotNull();
    await Assert.That(capturedJson!).Contains("velero-bak-abc123");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_VeleroRestoreBody_ContainsNamespaceMapping_WhenProvided()
  {
    var restore = MakeRestore(namespaceMapping: new Dictionary<string, string>
    {
      ["default"] = "restored-ns",
    });
    _client.GetAsync<Backup>("my-backup", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(MakeCompleteBackup(veleroBackupName: "velero-bak-abc123"));

    string? capturedJson = null;
    _customObjects.When(c => c.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "restores",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>()))
      .Do(c => capturedJson = JsonSerializer.Serialize(c.Args()[0]));
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "restores",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    await ReconcileAsync(restore);

    await Assert.That(capturedJson!).Contains("namespaceMapping");
    await Assert.That(capturedJson!).Contains("restored-ns");
  }

  [Test]
  public async Task ReconcileAsync_Waiting_SetsRestoringTrue_AndVeleroRestoreName()
  {
    var restore = MakeRestore();
    _client.GetAsync<Backup>("my-backup", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(MakeCompleteBackup(veleroBackupName: "velero-bak-abc123"));
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "restores",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    await ReconcileAsync(restore);

    await Assert.That(HasCondition(restore, Restore.ConditionType.Restoring, "True")).IsTrue();
    await Assert.That(restore.Status.VeleroRestoreName).IsNotNull();
    await Assert.That(restore.Status.StartedAt).IsNotNull();
  }

  // ─── InProgress state ─────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_InProgress_StaysRestoring_WhenVeleroPhaseIsInProgress()
  {
    var veleroRestoreName = "default-my-restore-rst";
    var restore = MakeRestore(restoring: true, veleroRestoreName: veleroRestoreName);

    await ReconcileAsync(restore, veleroPhase: VeleroRestore.Phases.InProgress);

    await Assert.That(HasCondition(restore, Restore.ConditionType.Complete, "True")).IsFalse();
    await Assert.That(HasCondition(restore, Restore.ConditionType.Failed, "True")).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_InProgress_TransitionsToComplete_WhenVeleroPhaseIsCompleted()
  {
    var veleroRestoreName = "default-my-restore-rst";
    var restore = MakeRestore(restoring: true, veleroRestoreName: veleroRestoreName);

    await ReconcileAsync(restore, veleroPhase: VeleroRestore.Phases.Completed);

    await Assert.That(HasCondition(restore, Restore.ConditionType.Complete, "True")).IsTrue();
    await Assert.That(restore.Status.CompletedAt).IsNotNull();
  }

  [Test]
  public async Task ReconcileAsync_InProgress_SetsRestoringFalse_WhenVeleroPhaseIsCompleted()
  {
    var veleroRestoreName = "default-my-restore-rst";
    var restore = MakeRestore(restoring: true, veleroRestoreName: veleroRestoreName);

    await ReconcileAsync(restore, veleroPhase: VeleroRestore.Phases.Completed);

    await Assert.That(HasCondition(restore, Restore.ConditionType.Restoring, "False")).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_InProgress_TransitionsToFailed_WhenVeleroPhaseIsFailed()
  {
    var veleroRestoreName = "default-my-restore-rst";
    var restore = MakeRestore(restoring: true, veleroRestoreName: veleroRestoreName);

    await ReconcileAsync(restore, veleroPhase: VeleroRestore.Phases.Failed,
      veleroRestoreFailureReason: "storage error");

    await Assert.That(HasCondition(restore, Restore.ConditionType.Failed, "True")).IsTrue();
    await Assert.That(restore.Status.Message!).Contains("Failed");
  }

  [Test]
  public async Task ReconcileAsync_InProgress_TransitionsToFailed_WhenVeleroPhaseIsPartiallyFailed()
  {
    var veleroRestoreName = "default-my-restore-rst";
    var restore = MakeRestore(restoring: true, veleroRestoreName: veleroRestoreName);

    await ReconcileAsync(restore, veleroPhase: VeleroRestore.Phases.PartiallyFailed);

    await Assert.That(HasCondition(restore, Restore.ConditionType.Failed, "True")).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_InProgress_RequeuesShort_WhenVeleroPhaseIsInProgress()
  {
    var veleroRestoreName = "default-my-restore-rst";
    var restore = MakeRestore(restoring: true, veleroRestoreName: veleroRestoreName);
    SetupRawApiFor(restore, VeleroRestore.Phases.InProgress);

    var result = await _controller.ReconcileAsync(restore, CancellationToken.None);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(30));
  }

  // ─── Terminal states ──────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_CompleteState_RequeuesAfterFiveMinutes()
  {
    var restore = MakeRestore(complete: true);

    var result = await ReconcileAsync_Result(restore);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(5));
  }

  [Test]
  public async Task ReconcileAsync_FailedState_RequeuesAfterFiveMinutes()
  {
    var restore = MakeRestore(failed: true);

    var result = await ReconcileAsync_Result(restore);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(5));
  }

  private async Task<KubeOps.Abstractions.Reconciliation.ReconciliationResult<Restore>> ReconcileAsync_Result(Restore restore)
  {
    SetupRawApiFor(restore);
    return await _controller.ReconcileAsync(restore, CancellationToken.None);
  }

  // ─── TargetClusterRef namespace mapping ───────────────────────────────────

  [Test]
  public async Task ReconcileAsync_Waiting_VeleroRestoreBody_UsesDefaultNamespace_WhenTargetClusterRefSet()
  {
    var restore = new Restore
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Restore",
      Metadata = new V1ObjectMeta { Name = "my-restore", NamespaceProperty = "default", Uid = "restore-uid-1234" },
      Spec = new Restore.RestoreSpec
      {
        BackupRef = new Backup.ResourceRef { Name = "my-backup" },
        TargetClusterRef = new Backup.ResourceRef { Name = "target-cluster" },
      },
      Status = new Restore.RestoreStatus(),
    };
    _client.GetAsync<Backup>("my-backup", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(MakeCompleteBackup(veleroBackupName: "velero-bak-abc123"));
    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "restores",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    await ReconcileAsync(restore);

    // Must still create the Velero Restore.
    await _customObjects.Received().CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "restores",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  // ─── DeletedAsync ──────────────────────────────────────────────────────────

  [Test]
  public async Task DeletedAsync_ReturnsSuccess()
  {
    var restore = MakeRestore();
    var result = await _controller.DeletedAsync(restore, CancellationToken.None);
    await Assert.That(result).IsNotNull();
  }
}
