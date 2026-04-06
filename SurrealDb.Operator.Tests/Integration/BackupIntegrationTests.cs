using k8s.Models;
using SurrealDb.Operator.Crd;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// End-to-end integration tests for the backup subsystem.
/// Runs the operator in-process against the active Kubernetes cluster.
/// VolSync is NOT required — tests verify controller behaviour and status transitions only.
/// </summary>
public class BackupIntegrationTests
{
  private static readonly KubernetesOperatorFixture Fixture = new();
  private static readonly TimeSpan ReconcileTimeout = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

  [Before(Class)]
  public static Task ClassSetup() => Task.CompletedTask;

  [After(Class)]
  public static Task ClassTeardown()
  {
    Fixture.Dispose();
    return Task.CompletedTask;
  }

  // ─── BackupDestination ────────────────────────────────────────────────────

  [Test]
  public async Task CreateBackupDestination_WithMissingSecret_SetsReadyFalseWithCondition()
  {
    var destName = "inttest-dest-no-secret";
    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Restic,
        Restic = new BackupDestination.ResticDestinationSpec
        {
          RepositorySecretRef = new BackupDestination.SecretRef { Name = "nonexistent-secret" },
        },
      },
    });

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => d?.Status.Conditions?.Any() == true,
      "BackupDestination status.conditions not set within timeout");

    var dest = await Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace);
    await Assert.That(dest).IsNotNull();
    await Assert.That(dest!.Status.Ready).IsFalse();
    var condition = dest.Status.Conditions!.Single(c => c.Type == "Ready");
    await Assert.That(condition.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("ValidationFailed");
  }

  [Test]
  public async Task CreateBackupDestination_WithExistingSecret_SetsReadyTrue()
  {
    var secretName = "inttest-restic-config";
    var destName = "inttest-dest-valid";

    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string>
      {
        ["RESTIC_REPOSITORY"] = "s3:https://s3.amazonaws.com/test-bucket/surrealdb",
        ["RESTIC_PASSWORD"] = "test-password",
      },
    });

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Restic,
        Restic = new BackupDestination.ResticDestinationSpec
        {
          RepositorySecretRef = new BackupDestination.SecretRef { Name = secretName },
        },
      },
    });

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => d?.Status.Ready == true,
      "BackupDestination did not become ready within timeout");

    var dest = await Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace);
    await Assert.That(dest!.Status.Ready).IsTrue();
  }

  // ─── Backup (manual) ──────────────────────────────────────────────────────

  [Test]
  public async Task CreateManualBackup_ForMemoryCluster_SetsPhaseToFailed()
  {
    var secretName = "inttest-mem-restic-secret";
    var clusterName = "inttest-mem-cluster";
    var destName = "inttest-mem-dest";
    var backupName = "inttest-mem-backup";

    // Secret and destination must exist and be ready before backup controller proceeds.
    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string> { ["RESTIC_REPOSITORY"] = "s3:test", ["RESTIC_PASSWORD"] = "pw" },
    });

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Restic,
        Restic = new BackupDestination.ResticDestinationSpec
        {
          RepositorySecretRef = new BackupDestination.SecretRef { Name = secretName },
        },
      },
    });

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => d?.Status.Ready == true,
      "BackupDestination did not become ready before memory backup test");

    await Fixture.Client.CreateAsync(new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = clusterName, NamespaceProperty = Fixture.Namespace },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Storage = new SurrealDbCluster.StorageSpec { Backend = StorageBackend.Memory },
      },
    });

    await Fixture.Client.CreateAsync(new Backup
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Backup",
      Metadata = new V1ObjectMeta { Name = backupName, NamespaceProperty = Fixture.Namespace },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = clusterName },
        DestinationRef = new Backup.ResourceRef { Name = destName },
      },
    });

    await WaitForAsync(
      () => Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace),
      b => b?.Status.Conditions?.Any(c => c.Type == Backup.ConditionType.Failed && c.Status == "True") == true,
      "Backup for memory cluster did not transition to Failed within timeout");

    var backup = await Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace);
    await Assert.That(backup).IsNotNull();
    await Assert.That(backup!.Status.Conditions?.Any(c => c.Type == Backup.ConditionType.Failed && c.Status == "True")).IsTrue();
    await Assert.That(backup.Status.Message!.ToLowerInvariant()).Contains("memory");
  }

  // ─── BackupSchedule ───────────────────────────────────────────────────────

  [Test]
  public async Task CreateBackupSchedule_CreatesBackupCr_WhenTriggered()
  {
    var scheduleName = "inttest-schedule";
    var secretName = "inttest-schedule-secret";
    var destName = "inttest-schedule-dest";

    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string> { ["RESTIC_REPOSITORY"] = "s3:test", ["RESTIC_PASSWORD"] = "pw" },
    });

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Restic,
        Restic = new BackupDestination.ResticDestinationSpec
        {
          RepositorySecretRef = new BackupDestination.SecretRef { Name = secretName },
        },
      },
    });

    await Fixture.Client.CreateAsync(new BackupSchedule
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupSchedule",
      Metadata = new V1ObjectMeta { Name = scheduleName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupSchedule.BackupScheduleSpec
      {
        ClusterRef = new BackupSchedule.ResourceRef { Name = "any-cluster" },
        DestinationRef = new BackupSchedule.ResourceRef { Name = destName },
        Schedule = "* * * * *",
        HardRetentionLimit = 10,
        Retain = new BackupSchedule.RetainSpec { Last = 5 },
      },
    });

    // Patch lastBackupTime to a past timestamp so the next occurrence has already elapsed.
    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace),
      s => s != null,
      "BackupSchedule not found after creation");

    var schedule = await Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace);
    schedule!.Status.LastBackupTime = "2020-01-01T00:00:00Z";
    await Fixture.Client.UpdateStatusAsync(schedule, CancellationToken.None);

    await WaitForAsync(
      async () =>
      {
        var all = await Fixture.Client.ListAsync<Backup>(Fixture.Namespace, null, CancellationToken.None);
        return all.Where(b =>
          b.Metadata.Labels?.TryGetValue("surrealdb.io/schedule", out var v) == true &&
          v == scheduleName).ToList();
      },
      backups => backups.Count > 0,
      "BackupSchedule did not create any Backup CRs within timeout");

    var created = (await Fixture.Client.ListAsync<Backup>(Fixture.Namespace, null, CancellationToken.None))
      .Where(b =>
        b.Metadata.Labels?.TryGetValue("surrealdb.io/schedule", out var v) == true &&
        v == scheduleName)
      .ToList();

    await Assert.That(created.Count).IsGreaterThan(0);
    await Assert.That(created[0].Metadata.Name).Contains(scheduleName);
  }

  // ─── Cascade deletion ─────────────────────────────────────────────────────

  [Test]
  public async Task DeleteBackupSchedule_CascadeDeletesOwnedBackupCrs()
  {
    var scheduleName = "inttest-cascade-sched";
    var secretName = "inttest-cascade-secret";
    var destName = "inttest-cascade-dest";

    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string> { ["RESTIC_REPOSITORY"] = "s3:test", ["RESTIC_PASSWORD"] = "pw" },
    });

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Restic,
        Restic = new BackupDestination.ResticDestinationSpec
        {
          RepositorySecretRef = new BackupDestination.SecretRef { Name = secretName },
        },
      },
    });

    await Fixture.Client.CreateAsync(new BackupSchedule
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupSchedule",
      Metadata = new V1ObjectMeta { Name = scheduleName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupSchedule.BackupScheduleSpec
      {
        ClusterRef = new BackupSchedule.ResourceRef { Name = "any-cluster" },
        DestinationRef = new BackupSchedule.ResourceRef { Name = destName },
        Schedule = "* * * * *",
        HardRetentionLimit = 10,
        Retain = new BackupSchedule.RetainSpec { Last = 5 },
      },
    });

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace),
      s => s != null,
      "BackupSchedule not found after creation");

    var schedule = await Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace);
    schedule!.Status.LastBackupTime = "2020-01-01T00:00:00Z";
    await Fixture.Client.UpdateStatusAsync(schedule, CancellationToken.None);

    await WaitForAsync(
      async () =>
      {
        var all = await Fixture.Client.ListAsync<Backup>(Fixture.Namespace, null, CancellationToken.None);
        return all.Where(b =>
          b.Metadata.Labels?.TryGetValue("surrealdb.io/schedule", out var v) == true &&
          v == scheduleName).ToList();
      },
      backups => backups.Count > 0,
      "BackupSchedule did not create a Backup CR before cascade-delete test");

    // Delete the schedule and verify owner-referenced Backup CRs are cascade-deleted.
    schedule = await Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace);
    await Fixture.Client.DeleteAsync(schedule!);

    await WaitForAsync(
      async () =>
      {
        var all = await Fixture.Client.ListAsync<Backup>(Fixture.Namespace, null, CancellationToken.None);
        return all.Where(b =>
          b.Metadata.Labels?.TryGetValue("surrealdb.io/schedule", out var v) == true &&
          v == scheduleName).ToList();
      },
      backups => backups.Count == 0,
      "Owned Backup CRs were not cascade-deleted after BackupSchedule removal");
  }

  private static async Task WaitForAsync<T>(
    Func<Task<T>> getValue,
    Func<T, bool> condition,
    string timeoutMessage)
  {
    var deadline = DateTimeOffset.UtcNow + ReconcileTimeout;
    while (DateTimeOffset.UtcNow < deadline)
    {
      if (condition(await getValue()))
        return;
      await Task.Delay(PollInterval);
    }
    throw new TimeoutException(timeoutMessage);
  }
}
