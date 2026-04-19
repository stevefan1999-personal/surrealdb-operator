using System.Net;
using System.Net.Http;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Controllers;

namespace SurrealDb.Operator.Tests;

public class BackupScheduleControllerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private readonly IKubernetes _kubernetes = Substitute.For<IKubernetes>();
  private readonly ICustomObjectsOperations _customObjects = Substitute.For<ICustomObjectsOperations>();
  private readonly BackupScheduleController _controller;

  public BackupScheduleControllerTests()
  {
    _kubernetes.CustomObjects.Returns(_customObjects);
    _controller = new BackupScheduleController(
      _client,
      _kubernetes,
      NullLogger<BackupScheduleController>.Instance);
  }

  private static BackupSchedule MakeSchedule(
    string name = "nightly",
    string ns = "default",
    string clusterName = "my-cluster",
    string destName = "my-dest",
    string schedule = "0 2 * * *",
    int hardRetentionLimit = 50,
    BackupSchedule.RetainSpec? retain = null,
    string? veleroScheduleName = null)
    => new()
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupSchedule",
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Uid = "schedule-uid-1234",
      },
      Spec = new BackupSchedule.BackupScheduleSpec
      {
        ClusterRef = new BackupSchedule.ResourceRef { Name = clusterName },
        DestinationRef = new BackupSchedule.ResourceRef { Name = destName },
        Schedule = schedule,
        HardRetentionLimit = hardRetentionLimit,
        Retain = retain ?? new BackupSchedule.RetainSpec { Last = 5 },
      },
      Status = new BackupSchedule.BackupScheduleStatus
      {
        VeleroScheduleName = veleroScheduleName,
      },
    };

  // "Active" = Complete=True, no Expired condition.
  private static Backup MakeActiveBackup(
    string name,
    string ns = "default",
    DateTime? createdAt = null,
    DateTime? expiresAt = null,
    string? veleroBackupName = null)
    => new()
    {
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        CreationTimestamp = createdAt ?? DateTime.UtcNow.AddHours(-1),
      },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = "my-cluster" },
        DestinationRef = new Backup.ResourceRef { Name = "my-dest" },
        ExpiresAt = expiresAt,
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

  // "Expired" = Complete=True + Expired=True.
  private static Backup MakeExpiredBackup(
    string name,
    string ns = "default",
    DateTime? createdAt = null,
    string? veleroBackupName = null)
    => new()
    {
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        CreationTimestamp = createdAt ?? DateTime.UtcNow.AddDays(-10),
      },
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
          new V1Condition
          {
            Type = Backup.ConditionType.Expired,
            Status = "True",
            Reason = "BackupExpired",
            Message = "Backup has expired",
            LastTransitionTime = DateTime.UtcNow,
          },
        ],
      },
    };

  private static Task<object> RawObjectAsync() => Task.FromResult<object>(new object());

  private void SetupCommonMocks(BackupSchedule schedule, IList<Backup>? backups = null)
  {
    var ns = schedule.Metadata.NamespaceProperty ?? "default";

    // All Backup list calls.
    _client.ListAsync<Backup>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(backups ?? new List<Backup>());

    // Velero Backups list (for SyncBackupCRsFromVeleroAsync) — empty by default.
    _client.ListAsync<VeleroBackup>(
      "velero", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<VeleroBackup>());

    // Velero Schedule apply.
    var veleroScheduleName = $"{ns}-{schedule.Metadata.Name}-sch";
    _customObjects.PatchNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "schedules", veleroScheduleName,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    // Velero Schedule status read.
    _customObjects.GetNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "schedules", veleroScheduleName,
      Arg.Any<CancellationToken>())
      .Returns(_ => Task.FromResult<object>("{}"));

    // UpdateStatusAsync for the schedule.
    _client.UpdateStatusAsync(schedule, Arg.Any<CancellationToken>())
      .Returns(schedule);

    // UpdateAsync for finalizer.
    _client.UpdateAsync(Arg.Any<BackupSchedule>(), Arg.Any<CancellationToken>())
      .Returns(schedule);
  }

  // ─── Cron parsing ─────────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_SetsReadyConditionFalse_WhenCronIsInvalid()
  {
    var schedule = MakeSchedule(schedule: "not-a-cron");
    SetupCommonMocks(schedule);

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    var condition = schedule.Status.Conditions!.Single(c => c.Type == "Ready");
    await Assert.That(condition.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("InvalidSchedule");
  }

  [Test]
  public async Task ReconcileAsync_RequeuesMaxInterval_WhenCronIsInvalid()
  {
    var schedule = MakeSchedule(schedule: "not-a-cron");
    SetupCommonMocks(schedule);

    var result = await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(10));
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyConditionTrue_WhenCronIsValid()
  {
    var schedule = MakeSchedule(schedule: "0 2 * * *");
    SetupCommonMocks(schedule);

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    var condition = schedule.Status.Conditions!.Single(c => c.Type == "Ready");
    await Assert.That(condition.Status).IsEqualTo("True");
    await Assert.That(condition.Reason).IsEqualTo("ScheduleActive");
  }

  // ─── Velero Schedule provisioning ────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_AppliesVeleroSchedule_InVeleroNamespace()
  {
    var schedule = MakeSchedule(name: "nightly", ns: "default", schedule: "0 2 * * *");
    SetupCommonMocks(schedule);

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _customObjects.Received().PatchNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "schedules",
      Arg.Is<string>(n => n == "default-nightly-sch"),
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_VeleroScheduleBody_ContainsCronExpression()
  {
    var schedule = MakeSchedule(schedule: "0 3 * * *");
    SetupCommonMocks(schedule);

    string? capturedJson = null;
    var veleroScheduleName = "default-nightly-sch";
    _customObjects.When(c => c.PatchNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "schedules", veleroScheduleName,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>()))
      .Do(c =>
      {
        var patch = c.Args()[0] as k8s.Models.V1Patch;
        capturedJson = patch?.Content as string;
      });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await Assert.That(capturedJson).IsNotNull();
    await Assert.That(capturedJson!).Contains("0 3 * * *");
  }

  [Test]
  public async Task ReconcileAsync_VeleroScheduleBody_ContainsCorrectStorageLocation()
  {
    var schedule = MakeSchedule(destName: "my-dest");
    SetupCommonMocks(schedule);

    string? capturedJson = null;
    var veleroScheduleName = "default-nightly-sch";
    _customObjects.When(c => c.PatchNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "schedules", veleroScheduleName,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>()))
      .Do(c =>
      {
        var patch = c.Args()[0] as k8s.Models.V1Patch;
        capturedJson = patch?.Content as string;
      });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    // BSL name = {ns}-{destName}
    await Assert.That(capturedJson!).Contains("default-my-dest");
  }

  [Test]
  public async Task ReconcileAsync_SetsVeleroScheduleName_InStatus()
  {
    var schedule = MakeSchedule(name: "nightly", ns: "default");
    SetupCommonMocks(schedule);

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await Assert.That(schedule.Status.VeleroScheduleName).IsEqualTo("default-nightly-sch");
  }

  // ─── Mirror Velero Backups → our Backup CRs ──────────────────────────────

  [Test]
  public async Task ReconcileAsync_CreatesMirrorBackupCr_ForEachUnmirroredVeleroBackup()
  {
    var schedule = MakeSchedule(name: "nightly", clusterName: "my-cluster");
    var veleroScheduleName = "default-nightly-sch";

    var veleroBackup = new VeleroBackup
    {
      Metadata = new V1ObjectMeta
      {
        Name = "velero-bak-001",
        CreationTimestamp = DateTime.UtcNow.AddMinutes(-10),
      },
      Status = new VeleroBackup.VeleroBackupStatus { Phase = VeleroBackup.Phases.Completed },
    };

    // ListAsync<VeleroBackup> returns our fake velero backup.
    _client.ListAsync<VeleroBackup>(
      "velero",
      Arg.Is<string?>(s => s != null && s.Contains(veleroScheduleName)),
      Arg.Any<CancellationToken>())
      .Returns(new List<VeleroBackup> { veleroBackup });

    // ListAsync<Backup> for existing mirrors: empty.
    _client.ListAsync<Backup>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<Backup>());

    _customObjects.PatchNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "schedules", veleroScheduleName,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());
    _customObjects.GetNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "schedules", veleroScheduleName,
      Arg.Any<CancellationToken>())
      .Returns(_ => Task.FromResult<object>("{}"));
    _client.UpdateStatusAsync(schedule, Arg.Any<CancellationToken>()).Returns(schedule);
    _client.UpdateAsync(Arg.Any<BackupSchedule>(), Arg.Any<CancellationToken>()).Returns(schedule);
    _client.CreateAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>()).Returns(new Backup());

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<Backup>(b =>
        b.Status.VeleroBackupName == "velero-bak-001" &&
        b.Metadata.Labels!.ContainsKey("surrealdb.io/schedule")),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_DoesNotCreateMirrorBackupCr_WhenAlreadyMirrored()
  {
    var schedule = MakeSchedule(name: "nightly", clusterName: "my-cluster");
    var veleroScheduleName = "default-nightly-sch";

    var veleroBackup = new VeleroBackup
    {
      Metadata = new V1ObjectMeta { Name = "velero-bak-001", CreationTimestamp = DateTime.UtcNow },
      Status = new VeleroBackup.VeleroBackupStatus { Phase = VeleroBackup.Phases.Completed },
    };

    // This backup is already mirrored.
    var existingMirror = MakeActiveBackup("my-cluster-nightly-mirror", veleroBackupName: "velero-bak-001");

    _client.ListAsync<VeleroBackup>(
      "velero",
      Arg.Is<string?>(s => s != null && s.Contains(veleroScheduleName)),
      Arg.Any<CancellationToken>())
      .Returns(new List<VeleroBackup> { veleroBackup });
    _client.ListAsync<Backup>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<Backup> { existingMirror });

    SetupCommonMocks(schedule, new List<Backup> { existingMirror });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_MirrorBackupCr_HasOwnerReferenceToSchedule()
  {
    var schedule = MakeSchedule(name: "nightly", clusterName: "my-cluster");
    schedule.Metadata.Uid = "schedule-uid-abc";
    var veleroScheduleName = "default-nightly-sch";

    var veleroBackup = new VeleroBackup
    {
      Metadata = new V1ObjectMeta { Name = "velero-bak-002", CreationTimestamp = DateTime.UtcNow },
      Status = new VeleroBackup.VeleroBackupStatus { Phase = VeleroBackup.Phases.InProgress },
    };

    _client.ListAsync<VeleroBackup>(
      "velero",
      Arg.Is<string?>(s => s != null && s.Contains(veleroScheduleName)),
      Arg.Any<CancellationToken>())
      .Returns(new List<VeleroBackup> { veleroBackup });
    _client.ListAsync<Backup>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<Backup>());

    SetupCommonMocks(schedule);

    Backup? createdBackup = null;
    _client.When(c => c.CreateAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>()))
      .Do(c => createdBackup = (Backup)c.Args()[0]);
    _client.CreateAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>()).Returns(new Backup());

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await Assert.That(createdBackup).IsNotNull();
    await Assert.That(createdBackup!.Metadata.OwnerReferences).IsNotNull();
    await Assert.That(createdBackup.Metadata.OwnerReferences!.Any(r => r.Uid == "schedule-uid-abc")).IsTrue();
  }

  // ─── GFS retention pass ───────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_MarksActiveBackupExpired_WhenExpiresAtInPast()
  {
    var schedule = MakeSchedule();
    var stale = MakeActiveBackup("stale-backup", expiresAt: DateTime.UtcNow.AddHours(-1));
    SetupCommonMocks(schedule, new List<Backup> { stale });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().UpdateStatusAsync(
      Arg.Is<Backup>(b =>
        b.Metadata.Name == "stale-backup" &&
        b.Status.Conditions!.Any(c => c.Type == Backup.ConditionType.Expired && c.Status == "True")),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_MarksOlderActiveBackupsExpired_WhenOutsideLastNWindow()
  {
    var schedule = MakeSchedule(retain: new BackupSchedule.RetainSpec { Last = 1 });
    var newest = MakeActiveBackup("backup-new", createdAt: DateTime.UtcNow.AddHours(-1));
    var oldest = MakeActiveBackup("backup-old", createdAt: DateTime.UtcNow.AddHours(-10));
    SetupCommonMocks(schedule, new List<Backup> { newest, oldest });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().UpdateStatusAsync(
      Arg.Is<Backup>(b =>
        b.Metadata.Name == "backup-old" &&
        b.Status.Conditions!.Any(c => c.Type == Backup.ConditionType.Expired && c.Status == "True")),
      Arg.Any<CancellationToken>());
    await _client.DidNotReceive().UpdateStatusAsync(
      Arg.Is<Backup>(b =>
        b.Metadata.Name == "backup-new" &&
        b.Status.Conditions!.Any(c => c.Type == Backup.ConditionType.Expired && c.Status == "True")),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_DeletesDataMissingBackups()
  {
    var schedule = MakeSchedule();
    var ghost = new Backup
    {
      Metadata = new V1ObjectMeta { Name = "ghost-backup", NamespaceProperty = "default" },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = "my-cluster" },
        DestinationRef = new Backup.ResourceRef { Name = "my-dest" },
      },
      Status = new Backup.BackupStatus
      {
        Conditions =
        [
          new V1Condition
          {
            Type = Backup.ConditionType.DataVerified,
            Status = "False",
            Reason = "SnapshotNotFound",
            Message = "Velero Backup not found",
            LastTransitionTime = DateTime.UtcNow,
          },
        ],
      },
    };
    SetupCommonMocks(schedule, new List<Backup> { ghost });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().DeleteAsync(
      Arg.Is<Backup>(b => b.Metadata.Name == "ghost-backup"),
      Arg.Any<CancellationToken>());
  }

  // ─── Hard retention limit (GC) ────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_HardLimit_DeletesOldestExpiredFirst()
  {
    var schedule = MakeSchedule(hardRetentionLimit: 1);
    var old = MakeExpiredBackup("old-backup", createdAt: DateTime.UtcNow.AddDays(-20));
    var recent = MakeExpiredBackup("recent-backup", createdAt: DateTime.UtcNow.AddDays(-1));
    SetupCommonMocks(schedule, new List<Backup> { old, recent });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().DeleteAsync(
      Arg.Is<Backup>(b => b.Metadata.Name == "old-backup"),
      Arg.Any<CancellationToken>());
    await _client.DidNotReceive().DeleteAsync(
      Arg.Is<Backup>(b => b.Metadata.Name == "recent-backup"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_HardLimit_DoesNotDelete_WhenWithinLimit()
  {
    var schedule = MakeSchedule(hardRetentionLimit: 5);
    var backups = Enumerable.Range(0, 3)
      .Select(i => MakeExpiredBackup($"backup-{i}"))
      .ToList();
    SetupCommonMocks(schedule, backups);

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.DidNotReceive().DeleteAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>());
  }

  // ─── Propagate expirations to Velero DeleteBackupRequests ─────────────────

  [Test]
  public async Task ReconcileAsync_CreatesDeleteBackupRequest_ForEachExpiredBackupWithVeleroName()
  {
    var schedule = MakeSchedule();
    var expired = MakeExpiredBackup("my-expired-bak", veleroBackupName: "velero-bak-xyz");
    SetupCommonMocks(schedule, new List<Backup> { expired });

    _customObjects.CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "deletebackuprequests",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _customObjects.Received().CreateNamespacedCustomObjectAsync(
      Arg.Is<object>(body => JsonSerializer.Serialize(body).Contains("velero-bak-xyz")),
      "velero.io", "v1", "velero", "deletebackuprequests",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_DoesNotCreateDeleteBackupRequest_WhenVeleroNameMissing()
  {
    var schedule = MakeSchedule();
    var expired = MakeExpiredBackup("my-expired-bak"); // no veleroBackupName
    SetupCommonMocks(schedule, new List<Backup> { expired });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _customObjects.DidNotReceive().CreateNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "deletebackuprequests",
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  // ─── Status counts ────────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_UpdatesActiveAndExpiredCounts()
  {
    var schedule = MakeSchedule(retain: new BackupSchedule.RetainSpec { Last = 10 });
    var active1 = MakeActiveBackup("active-1");
    var active2 = MakeActiveBackup("active-2");
    var expired1 = MakeExpiredBackup("expired-1");
    SetupCommonMocks(schedule, new List<Backup> { active1, active2, expired1 });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await Assert.That(schedule.Status.ActiveBackups).IsEqualTo(2);
    await Assert.That(schedule.Status.ExpiredBackups).IsEqualTo(1);
  }

  [Test]
  public async Task ReconcileAsync_UpdatesStatusAsync_AfterReconcile()
  {
    var schedule = MakeSchedule();
    SetupCommonMocks(schedule);

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().UpdateStatusAsync(schedule, Arg.Any<CancellationToken>());
  }

  // ─── DeletedAsync ──────────────────────────────────────────────────────────

  [Test]
  public async Task DeletedAsync_DeletesVeleroSchedule_WhenVeleroScheduleNameSet()
  {
    var schedule = MakeSchedule(veleroScheduleName: "default-nightly-sch");
    _customObjects.DeleteNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "schedules", "default-nightly-sch",
      Arg.Any<k8s.Models.V1DeleteOptions?>(), Arg.Any<int?>(), Arg.Any<bool?>(), Arg.Any<string?>(),
      Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    await _controller.DeletedAsync(schedule, CancellationToken.None);

    await _customObjects.Received().DeleteNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "schedules", "default-nightly-sch",
      Arg.Any<k8s.Models.V1DeleteOptions?>(), Arg.Any<int?>(), Arg.Any<bool?>(), Arg.Any<string?>(),
      Arg.Any<string?>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task DeletedAsync_ReturnsSuccess()
  {
    var schedule = MakeSchedule();
    var result = await _controller.DeletedAsync(schedule, CancellationToken.None);
    await Assert.That(result).IsNotNull();
  }
}
