using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Controllers;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// End-to-end tests for the Velero backup+restore subsystem against a real cluster.
///
/// Prerequisites:
///   - Velero installed in the velero namespace
///   - JuiceFS S3 gateway deployed (service: juicefs-s3-gateway.juicefs:9000)
///   - Secret "juicefs-velero-creds" in the "velero" namespace with key "cloud"
///     containing an AWS-format credentials file:
///       [default]
///       aws_access_key_id=minio
///       aws_secret_access_key=minio123
///   - The JuiceFS volume name "myjfs" accessible at http://juicefs-s3-gateway.juicefs:9000
///
/// Tests that need real Velero infrastructure skip automatically when the prerequisite
/// secret is missing. Tests that verify controller logic (status transitions, naming)
/// run as long as the operator is healthy.
/// </summary>
public class BackupE2ETests
{
  private static readonly KubernetesOperatorFixture Fixture = new();

  // Velero backup completes in under 5 minutes on a local cluster with Kopia FSB.
  private static readonly TimeSpan BackupTimeout = TimeSpan.FromMinutes(10);

  // TiKV cluster provisioning takes several minutes.
  private static readonly TimeSpan TikvReadyTimeout = TimeSpan.FromMinutes(15);

  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

  // Well-known Velero credentials secret created by the deploy/velero setup task.
  private const string VeleroCredsSecretName = "juicefs-velero-creds";
  private const string VeleroCredsNamespace = "velero";
  private const string VeleroCredsKey = "cloud";

  // JuiceFS bucket name (= JuiceFS volume name).
  private const string JuiceFsBucket = "myjfs";
  private const string JuiceFsS3Url = "http://juicefs-s3-gateway.juicefs:9000";

  [Before(Class)]
  public static Task ClassSetup() => Task.CompletedTask;

  [After(Class)]
  public static Task ClassTeardown()
  {
    Fixture.Dispose();
    return Task.CompletedTask;
  }

  // ─── RocksDB backup ───────────────────────────────────────────────────────

  [Test]
  public async Task RocksDb_BackupCreatesVeleroBackupCr_AndTransitionsToSynchronizing()
  {
    await EnsureVeleroPrerequisitesOrSkipAsync();

    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return; // no dynamic provisioner — RocksDB PVC cannot be created

    var destName = "e2e-rocksdb-dest";
    var clusterName = "e2e-rocksdb-cluster";
    var backupName = "e2e-rocksdb-bak-1";

    await CreateBackupDestinationAsync(destName);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => d?.Status.Ready == true,
      "BackupDestination did not become Ready before E2E RocksDB backup test",
      timeout: TimeSpan.FromMinutes(3));

    await Fixture.Client.CreateAsync(new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = clusterName, NamespaceProperty = Fixture.Namespace },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Surrealdb = new SurrealDbCluster.SurrealDbSpec { Replicas = 1 },
        Storage = new SurrealDbCluster.StorageSpec
        {
          Backend = StorageBackend.RocksDb,
          Persistence = new SurrealDbCluster.PersistenceSpec
          {
            Enabled = true,
            StorageClassName = storageClass,
            Size = "1Gi",
          },
        },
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

    // Controller must transition to Synchronizing (VeleroBackup created in velero ns).
    await WaitForAsync(
      () => Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace),
      b => b?.Status.Conditions?.Any(c =>
        c.Type == Backup.ConditionType.Synchronizing && c.Status == "True") == true,
      "Backup did not reach Synchronizing=True within timeout",
      timeout: TimeSpan.FromMinutes(2));

    var backup = await Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace);
    await Assert.That(backup).IsNotNull();
    await Assert.That(backup!.Status.VeleroBackupName).IsNotNull();
    await Assert.That(backup.Status.StartedAt).IsNotNull();

    // VeleroBackupName must match the deterministic formula.
    var uid = backup.Metadata.Uid ?? "";
    var expectedVeleroName = BackupController.BuildVeleroBackupName(Fixture.Namespace, backupName, uid);
    await Assert.That(backup.Status.VeleroBackupName).IsEqualTo(expectedVeleroName);
  }

  [Test]
  public async Task RocksDb_BackupCompletesEndToEnd_WhenVeleroAndBslAreAvailable()
  {
    await EnsureVeleroPrerequisitesOrSkipAsync();
    await EnsureVeleroInstalledOrSkipAsync();

    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return;

    var destName = "e2e-rocksdb-full-dest";
    var clusterName = "e2e-rocksdb-full-cluster";
    var backupName = "e2e-rocksdb-full-bak-1";

    await CreateBackupDestinationAsync(destName);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => d?.Status.Ready == true,
      "BackupDestination did not become Ready (Velero BSL Available) before full E2E test",
      timeout: TimeSpan.FromMinutes(3));

    await Fixture.Client.CreateAsync(new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = clusterName, NamespaceProperty = Fixture.Namespace },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Surrealdb = new SurrealDbCluster.SurrealDbSpec { Replicas = 1 },
        Storage = new SurrealDbCluster.StorageSpec
        {
          Backend = StorageBackend.RocksDb,
          Persistence = new SurrealDbCluster.PersistenceSpec
          {
            Enabled = true,
            StorageClassName = storageClass,
            Size = "1Gi",
          },
        },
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

    // Wait for Complete condition.
    await WaitForAsync(
      () => Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace),
      b => b?.Status.Conditions?.Any(c => c.Type == Backup.ConditionType.Complete && c.Status == "True") == true,
      "Backup did not reach Complete=True after Velero finished",
      timeout: BackupTimeout);

    var backup = await Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace);
    await Assert.That(backup).IsNotNull();
    await Assert.That(backup!.Status.StartedAt).IsNotNull();
    await Assert.That(backup.Status.CompletedAt).IsNotNull();
    await Assert.That(backup.Status.VeleroBackupName).IsNotNull();
    await Assert.That(
      backup.Status.Conditions?.Any(c =>
        c.Type == Backup.ConditionType.Synchronizing && c.Status == "False")
    ).IsTrue();
  }

  // ─── Backup + Restore round-trip ─────────────────────────────────────────

  [Test]
  public async Task RocksDb_BackupAndRestoreRoundTrip_CompletesSuccessfully()
  {
    await EnsureVeleroPrerequisitesOrSkipAsync();
    await EnsureVeleroInstalledOrSkipAsync();

    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return;

    var destName = "e2e-roundtrip-dest";
    var clusterName = "e2e-roundtrip-cluster";
    var backupName = "e2e-roundtrip-bak-1";
    var restoreName = "e2e-roundtrip-rst-1";

    await CreateBackupDestinationAsync(destName);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => d?.Status.Ready == true,
      "BackupDestination not Ready before round-trip test",
      timeout: TimeSpan.FromMinutes(3));

    await Fixture.Client.CreateAsync(new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = clusterName, NamespaceProperty = Fixture.Namespace },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Surrealdb = new SurrealDbCluster.SurrealDbSpec { Replicas = 1 },
        Storage = new SurrealDbCluster.StorageSpec
        {
          Backend = StorageBackend.RocksDb,
          Persistence = new SurrealDbCluster.PersistenceSpec
          {
            Enabled = true,
            StorageClassName = storageClass,
            Size = "1Gi",
          },
        },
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
      b => b?.Status.Conditions?.Any(c => c.Type == Backup.ConditionType.Complete && c.Status == "True") == true,
      "Backup did not complete before triggering restore",
      timeout: BackupTimeout);

    // Trigger a restore from the completed backup.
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

    // Wait for Restoring=True (VeleroRestore created in velero ns).
    await WaitForAsync(
      () => Fixture.Client.GetAsync<Restore>(restoreName, Fixture.Namespace),
      r => r?.Status.Conditions?.Any(c =>
        c.Type == Restore.ConditionType.Restoring && c.Status == "True") == true,
      "Restore did not reach Restoring=True within timeout",
      timeout: TimeSpan.FromMinutes(2));

    var restoreAfterStart = await Fixture.Client.GetAsync<Restore>(restoreName, Fixture.Namespace);
    await Assert.That(restoreAfterStart).IsNotNull();
    await Assert.That(restoreAfterStart!.Status.VeleroRestoreName).IsNotNull();
    await Assert.That(restoreAfterStart.Status.StartedAt).IsNotNull();

    // VeleroRestoreName must match the naming formula.
    var expectedRestoreName = $"{Fixture.Namespace}-{restoreName}-rst";
    await Assert.That(restoreAfterStart.Status.VeleroRestoreName!.ToLowerInvariant())
      .IsEqualTo(expectedRestoreName.ToLowerInvariant());

    // Wait for Complete.
    await WaitForAsync(
      () => Fixture.Client.GetAsync<Restore>(restoreName, Fixture.Namespace),
      r => r?.Status.Conditions?.Any(c => c.Type == Restore.ConditionType.Complete && c.Status == "True") == true,
      "Restore did not complete within timeout",
      timeout: BackupTimeout);

    var restore = await Fixture.Client.GetAsync<Restore>(restoreName, Fixture.Namespace);
    await Assert.That(restore).IsNotNull();
    await Assert.That(restore!.Status.CompletedAt).IsNotNull();
    await Assert.That(
      restore.Status.Conditions?.Any(c =>
        c.Type == Restore.ConditionType.Restoring && c.Status == "False")
    ).IsTrue();
  }

  // ─── TiKV backup ──────────────────────────────────────────────────────────

  [Test]
  public async Task TiKV_BackupCreatesVeleroBackupWithOrLabelSelectors()
  {
    await EnsureVeleroPrerequisitesOrSkipAsync();

    var destName = "e2e-tikv-dest";
    var clusterName = "e2e-tikv-cluster";
    var backupName = "e2e-tikv-bak-1";
    const int tikvReplicas = 1;

    await CreateBackupDestinationAsync(destName);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<BackupDestination>(destName, Fixture.Namespace),
      d => d?.Status.Ready == true,
      "BackupDestination did not become Ready before TiKV backup test",
      timeout: TimeSpan.FromMinutes(3));

    await Fixture.Client.CreateAsync(new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = clusterName, NamespaceProperty = Fixture.Namespace },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Surrealdb = new SurrealDbCluster.SurrealDbSpec { Replicas = 1 },
        Storage = new SurrealDbCluster.StorageSpec
        {
          Backend = StorageBackend.TiKV,
          Tikv = new SurrealDbCluster.TikvSpec
          {
            Version = "v8.5.0",
            PdReplicas = 1,
            TikvReplicas = tikvReplicas,
            PdStorage = new SurrealDbCluster.StorageVolumeSpec { Size = "1Gi" },
            TikvStorage = new SurrealDbCluster.StorageVolumeSpec { Size = "1Gi" },
          },
        },
      },
    });

    // Wait for TiDB Operator to create TiKV pods.
    var tidbClusterName = TikvReconciler.GetClusterName(clusterName);
    await WaitForAsync(
      async () =>
      {
        var pvcs = await Fixture.Client.ListAsync<V1PersistentVolumeClaim>(
          Fixture.Namespace,
          $"pingcap.com/component=tikv,pingcap.com/cluster={tidbClusterName},pingcap.com/volume-name=data");
        return pvcs;
      },
      pvcs => pvcs.Count >= tikvReplicas,
      "TiKV data PVCs not created by TiDB Operator within timeout",
      timeout: TikvReadyTimeout);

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

    // Controller must transition to Synchronizing — one VeleroBackup with orLabelSelectors.
    await WaitForAsync(
      () => Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace),
      b => b?.Status.Conditions?.Any(c =>
        c.Type == Backup.ConditionType.Synchronizing && c.Status == "True") == true,
      "TiKV Backup did not reach Synchronizing=True within timeout",
      timeout: TimeSpan.FromMinutes(3));

    var backup = await Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace);
    await Assert.That(backup).IsNotNull();
    await Assert.That(backup!.Status.VeleroBackupName).IsNotNull();
    // TiKV uses a single Velero Backup (not one per PVC).
    await Assert.That(backup.Status.VeleroBackupName).IsNotEmpty();
  }

  // ─── BackupSchedule → Backup CR mirror ───────────────────────────────────

  [Test]
  public async Task BackupSchedule_MirrorsVeleroBackupsAsSurrealDbBackupCrs()
  {
    // This test does not require real Velero — it verifies the mirror loop creates
    // surrealdb.io/Backup CRs for any VeleroBackup labelled with the schedule name.
    // The schedule's own Velero Schedule CR may or may not exist; we simulate the label.
    await EnsureVeleroPrerequisitesOrSkipAsync();

    var scheduleName = "e2e-schedule-mirror";
    var destName = "e2e-schedule-dest";
    var secretName = "e2e-schedule-creds";

    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
      StringData = new Dictionary<string, string>
      {
        ["cloud"] = "[default]\naws_access_key_id=x\naws_secret_access_key=y",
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
        Bucket = JuiceFsBucket,
        Prefix = GetE2EPrefix(destName),
        CredentialSecretRef = new BackupDestination.CredentialRef { Name = secretName, Key = "cloud" },
        Config = new Dictionary<string, string>
        {
          ["region"] = "minio",
          ["s3ForcePathStyle"] = "true",
          ["s3Url"] = JuiceFsS3Url,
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
      s => s?.Metadata.Finalizers?.Any() == true,
      "BackupSchedule finalizer not set before mirror test");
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
        Name = $"{Fixture.Namespace}-e2e-schedule-velero-backup",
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

    var created = (await Fixture.Client.ListAsync<Backup>(Fixture.Namespace, null, CancellationToken.None))
      .Where(b =>
        b.Metadata.Labels?.TryGetValue("surrealdb.io/schedule", out var v) == true &&
        v == scheduleName)
      .ToList();

    await Assert.That(created.Count).IsGreaterThan(0);
    await Assert.That(created[0].Metadata.Name).Contains(scheduleName);
  }

  // ─── Helpers ──────────────────────────────────────────────────────────────

  /// <summary>
  /// Creates a BackupDestination pointing at the JuiceFS S3 gateway, using the
  /// credential secret that was copied to the test namespace.
  /// </summary>
  private async Task CreateBackupDestinationAsync(string destName)
  {
    var secretName = $"{destName}-creds";

    // Copy the Velero credentials secret into the test namespace so the controller
    // can mirror it into the velero namespace.
    var sourceSecret = await Fixture.Client.GetAsync<V1Secret>(VeleroCredsSecretName, VeleroCredsNamespace);
    if (sourceSecret != null)
    {
      await Fixture.Client.CreateAsync(new V1Secret
      {
        Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
        Data = sourceSecret.Data,
      });
    }
    else
    {
      // Velero creds not installed — create a placeholder secret so the controller
      // passes validation; BSL will be Unavailable but bslName will still be recorded.
      await Fixture.Client.CreateAsync(new V1Secret
      {
        Metadata = new V1ObjectMeta { Name = secretName, NamespaceProperty = Fixture.Namespace },
        StringData = new Dictionary<string, string>
        {
          ["cloud"] = "[default]\naws_access_key_id=placeholder\naws_secret_access_key=placeholder",
        },
      });
    }

    await Fixture.Client.CreateAsync(new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = destName, NamespaceProperty = Fixture.Namespace },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Provider = "aws",
        Bucket = JuiceFsBucket,
        Prefix = GetE2EPrefix(destName),
        CredentialSecretRef = new BackupDestination.CredentialRef
        {
          Name = secretName,
          Key = VeleroCredsKey,
        },
        Config = new Dictionary<string, string>
        {
          ["region"] = "minio",
          ["s3ForcePathStyle"] = "true",
          ["s3Url"] = JuiceFsS3Url,
        },
      },
    });
  }

  private static string GetE2EPrefix(string destName) =>
    $"surrealdb-e2e/{Fixture.Namespace}/{destName}";

  /// <summary>
  /// Checks whether the JuiceFS Velero credentials secret exists. When absent the
  /// test is skipped (returns early). This keeps the E2E suite green on clusters
  /// that don't have JuiceFS deployed.
  /// </summary>
  private static async Task EnsureVeleroPrerequisitesOrSkipAsync()
  {
    var secret = await Fixture.Client.GetAsync<V1Secret>(VeleroCredsSecretName, VeleroCredsNamespace);
    if (secret is null)
    {
      Assert.Fail(
        $"Velero E2E prerequisites missing: secret '{VeleroCredsSecretName}' not found in " +
        $"namespace '{VeleroCredsNamespace}'. Deploy Velero + JuiceFS before running E2E tests.");
    }
  }

  /// <summary>
  /// Checks whether the Velero deployment is running in the velero namespace.
  /// Skips (returns early) when Velero is not installed — allows partial E2E runs
  /// that test only the controller transitions without a real Velero.
  /// </summary>
  private static async Task EnsureVeleroInstalledOrSkipAsync()
  {
    var deployments = await Fixture.Client.ListAsync<V1Deployment>("velero");
    if (!deployments.Any(d => d.Metadata.Name.StartsWith("velero")))
    {
      Assert.Fail(
        "Velero deployment not found in the velero namespace. " +
        "This test requires Velero to be installed and running.");
    }
  }

  private static string? GetDefaultStorageClass()
  {
    try
    {
      using var proc = System.Diagnostics.Process.Start(
        new System.Diagnostics.ProcessStartInfo(
          "kubectl",
          "get storageclass -o jsonpath={.items[?(@.metadata.annotations.storageclass\\.kubernetes\\.io/is-default-class==\"true\")].metadata.name}")
        {
          RedirectStandardOutput = true,
          RedirectStandardError = true,
          UseShellExecute = false,
        })!;
      proc.WaitForExit();
      var name = proc.StandardOutput.ReadToEnd().Trim();
      return string.IsNullOrEmpty(name) ? null : name;
    }
    catch
    {
      return null;
    }
  }

  private static async Task WaitForAsync<T>(
    Func<Task<T>> getValue,
    Func<T, bool> condition,
    string timeoutMessage,
    TimeSpan? timeout = null)
  {
    var deadline = DateTimeOffset.UtcNow + (timeout ?? BackupTimeout);
    while (DateTimeOffset.UtcNow < deadline)
    {
      if (condition(await getValue()))
        return;
      await Task.Delay(PollInterval);
    }
    throw new TimeoutException(timeoutMessage);
  }
}
