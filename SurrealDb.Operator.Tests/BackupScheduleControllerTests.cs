using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Controllers;

namespace SurrealDb.Operator.Tests;

public class BackupScheduleControllerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private readonly BackupScheduleController _controller;

  public BackupScheduleControllerTests()
  {
    _controller = new BackupScheduleController(
      _client,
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
    string? lastBackupTime = null)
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
        LastBackupTime = lastBackupTime,
      },
    };

  // "Active" = Complete=True, no Expired condition.
  private static Backup MakeActiveBackup(
    string name,
    string ns = "default",
    DateTime? createdAt = null,
    DateTime? expiresAt = null)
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
    DateTime? createdAt = null)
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

  private void SetupEmptyBackupList() =>
    _client.ListAsync<Backup>(
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
    .Returns(new List<Backup>());

  // ─── Cron parsing ─────────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_SetsReadyConditionFalse_WhenCronIsInvalid()
  {
    var schedule = MakeSchedule(schedule: "not-a-cron");
    SetupEmptyBackupList();

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    var condition = schedule.Status.Conditions!.Single(c => c.Type == "Ready");
    await Assert.That(condition.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("InvalidSchedule");
  }

  [Test]
  public async Task ReconcileAsync_RequeuesMaxInterval_WhenCronIsInvalid()
  {
    var schedule = MakeSchedule(schedule: "not-a-cron");
    SetupEmptyBackupList();

    var result = await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(10));
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyConditionTrue_WhenCronIsValid()
  {
    var schedule = MakeSchedule(schedule: "0 2 * * *");
    SetupEmptyBackupList();

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    var condition = schedule.Status.Conditions!.Single(c => c.Type == "Ready");
    await Assert.That(condition.Status).IsEqualTo("True");
    await Assert.That(condition.Reason).IsEqualTo("ScheduleActive");
  }

  // ─── Backup creation ──────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_CreatesBackupCr_WhenScheduleIsDue()
  {
    // Set LastBackupTime to the distant past so the next occurrence has already passed.
    var schedule = MakeSchedule(schedule: "* * * * *", lastBackupTime: "2020-01-01T00:00:00Z");
    SetupEmptyBackupList();

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().CreateAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_DoesNotCreateBackupCr_WhenScheduleNotYetDue()
  {
    // No LastBackupTime → nextOccurrence computed from UtcNow → always in the future.
    var schedule = MakeSchedule(schedule: "0 2 * * *");
    SetupEmptyBackupList();

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_AutoNamesBackup_WithClusterScheduleAndTimestamp()
  {
    var schedule = MakeSchedule(
      name: "nightly",
      clusterName: "my-cluster",
      schedule: "* * * * *",
      lastBackupTime: "2020-01-01T00:00:00Z");
    SetupEmptyBackupList();

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<Backup>(b =>
        b.Metadata.Name.StartsWith("my-cluster-nightly-") &&
        b.Metadata.Name.Length <= 63),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_CreatesBackup_WithCorrectClusterAndDestinationRefs()
  {
    var schedule = MakeSchedule(
      name: "nightly",
      clusterName: "my-cluster",
      destName: "my-dest",
      schedule: "* * * * *",
      lastBackupTime: "2020-01-01T00:00:00Z");
    SetupEmptyBackupList();

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<Backup>(b =>
        b.Spec.ClusterRef.Name == "my-cluster" &&
        b.Spec.DestinationRef.Name == "my-dest" &&
        b.Spec.ScheduleRef!.Name == "nightly"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_CreatesBackup_WithExpiresAtFromRetentionSpec()
  {
    var schedule = MakeSchedule(
      schedule: "* * * * *",
      lastBackupTime: "2020-01-01T00:00:00Z",
      retain: new BackupSchedule.RetainSpec { Daily = 7 });
    SetupEmptyBackupList();

    Backup? captured = null;
    _client.When(c => c.CreateAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>()))
      .Do(c => captured = (Backup)c.Args()[0]);
    var before = DateTime.UtcNow;

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await Assert.That(captured).IsNotNull();
    await Assert.That(captured!.Spec.ExpiresAt).IsNotNull();
    // Daily=7 means the farthest expiry window is 7 days from now.
    await Assert.That(captured.Spec.ExpiresAt!.Value).IsGreaterThan(before.AddDays(6));
    await Assert.That(captured.Spec.ExpiresAt.Value).IsLessThan(before.AddDays(8));
  }

  // ─── GFS retention pass ───────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_MarksActiveBackupExpired_WhenExpiresAtInPast()
  {
    var schedule = MakeSchedule();
    var stale = MakeActiveBackup("stale-backup", expiresAt: DateTime.UtcNow.AddHours(-1));
    _client.ListAsync<Backup>(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<Backup> { stale });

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
    // retain.Last = 1 → keep only the most recent; mark older ones Expired.
    var schedule = MakeSchedule(retain: new BackupSchedule.RetainSpec { Last = 1 });
    var newest = MakeActiveBackup("backup-new", createdAt: DateTime.UtcNow.AddHours(-1));
    var oldest = MakeActiveBackup("backup-old", createdAt: DateTime.UtcNow.AddHours(-10));
    _client.ListAsync<Backup>(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<Backup> { newest, oldest });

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
            Message = "No ReplicationSource found",
            LastTransitionTime = DateTime.UtcNow,
          },
        ],
      },
    };
    _client.ListAsync<Backup>(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<Backup> { ghost });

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
    _client.ListAsync<Backup>(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<Backup> { old, recent });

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
    _client.ListAsync<Backup>(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(backups);

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.DidNotReceive().DeleteAsync(Arg.Any<Backup>(), Arg.Any<CancellationToken>());
  }

  // ─── Status counts ────────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_UpdatesActiveAndExpiredCounts()
  {
    var schedule = MakeSchedule(retain: new BackupSchedule.RetainSpec { Last = 10 });
    var active1 = MakeActiveBackup("active-1");
    var active2 = MakeActiveBackup("active-2");
    var expired1 = MakeExpiredBackup("expired-1");
    _client.ListAsync<Backup>(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new List<Backup> { active1, active2, expired1 });

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await Assert.That(schedule.Status.ActiveBackups).IsEqualTo(2);
    await Assert.That(schedule.Status.ExpiredBackups).IsEqualTo(1);
  }

  [Test]
  public async Task ReconcileAsync_UpdatesStatusAsync_AfterReconcile()
  {
    var schedule = MakeSchedule();
    SetupEmptyBackupList();

    await _controller.ReconcileAsync(schedule, CancellationToken.None);

    await _client.Received().UpdateStatusAsync(schedule, Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task DeletedAsync_ReturnsSuccess()
  {
    var schedule = MakeSchedule();
    var result = await _controller.DeletedAsync(schedule, CancellationToken.None);
    await Assert.That(result).IsNotNull();
  }
}
