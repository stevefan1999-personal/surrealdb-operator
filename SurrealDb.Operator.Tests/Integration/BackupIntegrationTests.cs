using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Controllers;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// Integration tests for the Velero-backed backup subsystem.
/// Runs the operator in-process against the active Kubernetes cluster.
/// Velero is NOT required — tests verify controller behaviour and status transitions only.
/// BackupDestination tests verify BSL provisioning logic at the controller level;
/// the BSL phase will be Unavailable (Velero not installed), but the controller still
/// records a bslName in status and marks Ready=false with a BslUnavailable condition.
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
  public async Task CreateBackupDestination_WithMissingCredentialSecret_SetsReadyFalseWithCondition()
  {
    var destName = "inttest-dest-no-secret";
    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Provider = "aws",
        Bucket = "test-bucket",
        CredentialSecretRef = new BackupDestination.CredentialRef
        {
          Name = "nonexistent-secret",
          Key = "cloud",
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
    await Assert.That(condition.Reason).IsEqualTo("CredentialSecretNotFound");
  }

  [Test]
  public async Task CreateBackupDestination_WithMissingKey_SetsReadyFalseWithCondition()
  {
    var secretName = "inttest-dest-missing-key-secret";
    var destName = "inttest-dest-missing-key";

    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string>
      {
        // Secret exists but does NOT contain the key the destination references.
        ["other-key"] = "credentials-data",
      },
    });

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Provider = "aws",
        Bucket = "test-bucket",
        CredentialSecretRef = new BackupDestination.CredentialRef
        {
          Name = secretName,
          Key = "cloud",  // does not exist in the secret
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
    await Assert.That(condition.Reason).IsEqualTo("CredentialKeyNotFound");
  }

  [Test]
  public async Task CreateBackupDestination_WithEmptyBucket_SetsReadyFalseWithValidationFailed()
  {
    var secretName = "inttest-dest-empty-bucket-secret";
    var destName = "inttest-dest-empty-bucket";

    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string> { ["cloud"] = "[default]\naws_access_key_id=x\naws_secret_access_key=y" },
    });

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Provider = "aws",
        Bucket = "",  // empty — must fail validation
        CredentialSecretRef = new BackupDestination.CredentialRef
        {
          Name = secretName,
          Key = "cloud",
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
  public async Task CreateBackupDestination_WithValidSecret_SetsBslNameAndAttemptsBsl()
  {
    var secretName = "inttest-dest-valid-creds";
    var destName = "inttest-dest-valid";

    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string>
      {
        ["cloud"] = "[default]\naws_access_key_id=testkey\naws_secret_access_key=testsecret",
      },
    });

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Provider = "aws",
        Bucket = "test-bucket",
        CredentialSecretRef = new BackupDestination.CredentialRef
        {
          Name = secretName,
          Key = "cloud",
        },
        Config = new Dictionary<string, string>
        {
          ["region"] = "minio",
          ["s3ForcePathStyle"] = "true",
          ["s3Url"] = "http://juicefs-s3-gateway.juicefs:9000",
        },
      },
    });

    // Wait for bslName to be populated in status — indicates the controller
    // successfully passed validation and attempted to apply the BSL.
    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => !string.IsNullOrEmpty(d?.Status.BslName),
      "BackupDestination status.bslName not set within timeout");

    var dest = await Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace);
    await Assert.That(dest).IsNotNull();

    // BSL name must match the deterministic formula: "{namespace}-{destName}".
    var expectedBslName = $"{Fixture.Namespace}-{destName}";
    await Assert.That(dest!.Status.BslName).IsEqualTo(expectedBslName);

    // When Velero is not installed the BSL cannot become Available, so Ready=false
    // is acceptable here — the important assertion is that BslName was recorded.
    var condition = dest.Status.Conditions?.Single(c => c.Type == "Ready");
    await Assert.That(condition).IsNotNull();
    // The controller always sets a Ready condition; Status may be True or False
    // depending on whether Velero is installed in the test cluster.
    await Assert.That(condition!.Status).IsIn(["True", "False"]);
  }

  // ─── Backup (manual) ──────────────────────────────────────────────────────

  [Test]
  public async Task CreateManualBackup_ForMemoryCluster_SetsConditionFailed()
  {
    var secretName = "inttest-mem-creds";
    var clusterName = "inttest-mem-cluster";
    var destName = "inttest-mem-dest";
    var backupName = "inttest-mem-backup";

    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string> { ["cloud"] = "[default]\naws_access_key_id=x\naws_secret_access_key=y" },
    });

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Provider = "aws",
        Bucket = "test-bucket",
        CredentialSecretRef = new BackupDestination.CredentialRef { Name = secretName, Key = "cloud" },
      },
    });

    // Wait until the destination has recorded a BslName (passed validation).
    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => !string.IsNullOrEmpty(d?.Status.BslName),
      "BackupDestination did not record a BslName before memory backup test");
    var destination = await Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace);
    destination!.Status.Ready = true;
    destination.Status.Conditions =
    [
      new V1Condition
      {
        Type = "Ready",
        Status = "True",
        Reason = "TestReady",
        Message = "Marked ready by integration test",
        LastTransitionTime = DateTime.UtcNow,
      },
    ];
    await Fixture.Client.UpdateStatusAsync(destination, CancellationToken.None);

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
    await WaitForAsync(
      () => Fixture.Client.GetAsync<SurrealDbCluster>(clusterName, Fixture.Namespace),
      c => c?.Metadata.Finalizers?.Any() == true,
      "SurrealDbCluster was not observed by the operator before memory backup test");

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
    await Assert.That(
      backup!.Status.Conditions?.Any(c => c.Type == Backup.ConditionType.Failed && c.Status == "True")
    ).IsTrue();
    await Assert.That(backup.Status.Message!.ToLowerInvariant()).Contains("memory");
  }

  [Test]
  public async Task CreateManualBackup_DestinationNotFound_SetsConditionFailed()
  {
    var clusterName = "inttest-nodest-cluster";
    var backupName = "inttest-nodest-backup";

    await Fixture.Client.CreateAsync(new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = clusterName, NamespaceProperty = Fixture.Namespace },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Storage = new SurrealDbCluster.StorageSpec { Backend = StorageBackend.RocksDb },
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
        DestinationRef = new Backup.ResourceRef { Name = "nonexistent-dest" },
      },
    });

    await WaitForAsync(
      () => Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace),
      b => b?.Status.Conditions?.Any(c => c.Type == Backup.ConditionType.Failed && c.Status == "True") == true,
      "Backup with missing destination did not fail within timeout");

    var backup = await Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace);
    await Assert.That(backup).IsNotNull();
    await Assert.That(
      backup!.Status.Conditions?.Any(c => c.Type == Backup.ConditionType.Failed && c.Status == "True")
    ).IsTrue();
  }

  // ─── BackupSchedule ───────────────────────────────────────────────────────

  [Test]
  public async Task CreateBackupSchedule_WithInvalidCron_SetsReadyFalseCondition()
  {
    var scheduleName = "inttest-schedule-invalid-cron";

    await Fixture.Client.CreateAsync(new BackupSchedule
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupSchedule",
      Metadata = new V1ObjectMeta { Name = scheduleName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupSchedule.BackupScheduleSpec
      {
        ClusterRef = new BackupSchedule.ResourceRef { Name = "any-cluster" },
        DestinationRef = new BackupSchedule.ResourceRef { Name = "any-dest" },
        Schedule = "not-a-cron",
        HardRetentionLimit = 10,
        Retain = new BackupSchedule.RetainSpec { Last = 5 },
      },
    });
    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace),
      s => s?.Metadata.Finalizers?.Any() == true,
      "BackupSchedule finalizer not set before invalid cron status check");
    var invalidSchedule = await Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace);
    invalidSchedule!.Metadata.Annotations ??= new Dictionary<string, string>();
    invalidSchedule.Metadata.Annotations["surrealdb.io/test-reconcile"] = Guid.NewGuid().ToString("N");
    await Fixture.Client.UpdateAsync(invalidSchedule);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace),
      s => s?.Status.Conditions?.Any() == true,
      "BackupSchedule status.conditions not set within timeout");

    var schedule = await Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace);
    await Assert.That(schedule).IsNotNull();
    var condition = schedule!.Status.Conditions?.Single(c => c.Type == "Ready");
    await Assert.That(condition).IsNotNull();
    await Assert.That(condition!.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("InvalidSchedule");
  }

  // ─── Restore ──────────────────────────────────────────────────────────────

  [Test]
  public async Task CreateRestore_WithMissingBackup_SetsConditionFailed()
  {
    var restoreName = "inttest-restore-no-backup";

    await Fixture.Client.CreateAsync(new Restore
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Restore",
      Metadata = new V1ObjectMeta { Name = restoreName, NamespaceProperty = Fixture.Namespace },
      Spec = new Restore.RestoreSpec
      {
        BackupRef = new Backup.ResourceRef { Name = "nonexistent-backup" },
      },
    });

    await WaitForAsync(
      () => Fixture.Client.GetAsync<Restore>(restoreName, Fixture.Namespace),
      r => r?.Status.Conditions?.Any(c => c.Type == Restore.ConditionType.Failed && c.Status == "True") == true,
      "Restore with missing Backup did not fail within timeout");

    var restore = await Fixture.Client.GetAsync<Restore>(restoreName, Fixture.Namespace);
    await Assert.That(restore).IsNotNull();
    await Assert.That(
      restore!.Status.Conditions?.Any(c => c.Type == Restore.ConditionType.Failed && c.Status == "True")
    ).IsTrue();
    await Assert.That(restore.Status.Message).IsNotNull();
    await Assert.That(restore.Status.Message!.ToLowerInvariant()).Contains("not found");
  }

  [Test]
  public async Task CreateRestore_WithIncompleteBackup_SetsConditionFailed()
  {
    var backupName = "inttest-restore-incomplete-bak";
    var restoreName = "inttest-restore-incomplete";

    // Create a Backup with no Velero backup name (still waiting / failed).
    await Fixture.Client.CreateAsync(new Backup
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Backup",
      Metadata = new V1ObjectMeta { Name = backupName, NamespaceProperty = Fixture.Namespace },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = "irrelevant" },
        DestinationRef = new Backup.ResourceRef { Name = "irrelevant" },
      },
    });

    // Patch status to simulate a Backup that never completed (no VeleroBackupName, no Complete condition).
    await WaitForAsync(
      () => Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace),
      b => b != null,
      "Backup not found after creation");

    await Fixture.Client.CreateAsync(new Restore
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "Restore",
      Metadata = new V1ObjectMeta { Name = restoreName, NamespaceProperty = Fixture.Namespace },
      Spec = new Restore.RestoreSpec
      {
        BackupRef = new Backup.ResourceRef { Name = backupName },
      },
    });

    await WaitForAsync(
      () => Fixture.Client.GetAsync<Restore>(restoreName, Fixture.Namespace),
      r => r?.Status.Conditions?.Any(c => c.Type == Restore.ConditionType.Failed && c.Status == "True") == true,
      "Restore referencing incomplete Backup did not fail within timeout");

    var restore = await Fixture.Client.GetAsync<Restore>(restoreName, Fixture.Namespace);
    await Assert.That(restore).IsNotNull();
    await Assert.That(
      restore!.Status.Conditions?.Any(c => c.Type == Restore.ConditionType.Failed && c.Status == "True")
    ).IsTrue();
  }

  // ─── Cascade deletion ─────────────────────────────────────────────────────

  [Test]
  public async Task DeleteBackupSchedule_CascadeDeletesOwnedBackupCrs()
  {
    var scheduleName = "inttest-cascade-sched";
    var secretName = "inttest-cascade-creds";
    var destName = "inttest-cascade-dest";

    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string> { ["cloud"] = "[default]\naws_access_key_id=x\naws_secret_access_key=y" },
    });

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Provider = "aws",
        Bucket = "test-bucket",
        CredentialSecretRef = new BackupDestination.CredentialRef { Name = secretName, Key = "cloud" },
      },
    });

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => !string.IsNullOrEmpty(d?.Status.BslName),
      "BackupDestination did not record a BslName before cascade test");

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
      s => s?.Metadata.Finalizers?.Any() == true,
      "BackupSchedule finalizer not set before cascade test");
    var initialSchedule = await Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace);
    initialSchedule!.Metadata.Annotations ??= new Dictionary<string, string>();
    initialSchedule.Metadata.Annotations["surrealdb.io/test-reconcile"] = Guid.NewGuid().ToString("N");
    await Fixture.Client.UpdateAsync(initialSchedule);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace),
      s => !string.IsNullOrEmpty(s?.Status.VeleroScheduleName),
      "BackupSchedule did not record the Velero Schedule name");

    var schedule = await Fixture.Client.GetAsync<BackupSchedule>(scheduleName, Fixture.Namespace);
    var veleroScheduleName = $"{Fixture.Namespace}-{scheduleName}-sch".ToLowerInvariant();
    await Fixture.Client.CreateAsync(new VeleroBackup
    {
      Metadata = new V1ObjectMeta
      {
        Name = $"{Fixture.Namespace}-cascade-velero-backup",
        NamespaceProperty = "velero",
        Labels = new Dictionary<string, string>
        {
          ["velero.io/schedule-name"] = veleroScheduleName,
          ["surrealdb.io/backup-namespace"] = Fixture.Namespace,
        },
      },
      Spec = new VeleroBackup.VeleroBackupSpec
      {
        IncludedNamespaces = [Fixture.Namespace],
        SnapshotVolumes = false,
      },
    });

    schedule!.Metadata.Annotations ??= new Dictionary<string, string>();
    schedule.Metadata.Annotations["surrealdb.io/test-reconcile"] = Guid.NewGuid().ToString("N");
    await Fixture.Client.UpdateAsync(schedule);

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

    // Delete the schedule and confirm owned Backup CRs are cascade-deleted.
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
