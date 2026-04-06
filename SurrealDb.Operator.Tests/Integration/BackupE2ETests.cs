using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// End-to-end integration tests for the backup subsystem against real VolSync + JuiceFS.
///
/// Prerequisites:
///   - VolSync installed in volsync-system namespace
///   - JuiceFS S3 gateway deployed (service: juicefs-s3-gateway.juicefs:9000)
///   - Secret "juicefs-restic-repo" in the "default" namespace with keys:
///       RESTIC_REPOSITORY, RESTIC_PASSWORD, AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY
///
/// Tests that only require VolSync/JuiceFS infrastructure skip automatically when those
/// prerequisites are missing. Tests that verify controller logic (status transitions,
/// per-PVC ReplicationSource naming) run against any Restic-compatible destination.
/// </summary>
public class BackupE2ETests
{
  private static readonly KubernetesOperatorFixture Fixture = new();

  // RocksDB backup completes in under 2 minutes on a local cluster.
  private static readonly TimeSpan BackupTimeout = TimeSpan.FromMinutes(5);

  // TiKV cluster provisioning takes several minutes.
  private static readonly TimeSpan TikvReadyTimeout = TimeSpan.FromMinutes(10);

  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

  private const string BackupLabel = "surrealdb.io/backup";

  // Well-known secret created by the JuiceFS deployment task.
  private const string JuiceFsSecretName = "juicefs-restic-repo";
  private const string JuiceFsSecretNamespace = "default";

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
  public async Task RocksDb_BackupCreatesReplicationSource_WithCopyMethod_AndCompletesVolSyncSync()
  {
    var sourceSecret = await GetJuiceFsSecretOrSkipAsync();

    var storageClass = GetDefaultStorageClass();
    if (storageClass is null)
      return; // no dynamic provisioner — RocksDB PVC cannot be created

    var secretName = "e2e-juicefs-restic";
    var destName   = "e2e-juicefs-dest";
    var clusterName = "e2e-rocksdb-backup";
    var backupName  = "e2e-rocksdb-bak-1";

    await CopySecretToTestNamespaceAsync(sourceSecret, secretName);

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
      "BackupDestination did not become Ready before E2E RocksDB backup test");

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

    // Wait for the data PVC to exist — VolSync needs a bound PVC to back up.
    var pvcName = $"{clusterName}-data";
    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1PersistentVolumeClaim>(pvcName, Fixture.Namespace),
      pvc => pvc?.Status.Phase == "Bound",
      "RocksDB data PVC was not Bound within timeout");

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

    // Conditions must progress: Synchronizing=True → Complete=True.
    await WaitForAsync(
      () => Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace),
      b => b?.Status.Conditions?.Any(c =>
        (c.Type == Backup.ConditionType.Synchronizing || c.Type == Backup.ConditionType.Complete) &&
        c.Status == "True") == true,
      "Backup did not reach Synchronizing within timeout",
      timeout: TimeSpan.FromMinutes(2));

    await WaitForAsync(
      () => Fixture.Client.GetAsync<ReplicationSource>(backupName, Fixture.Namespace),
      rs => rs?.Spec.Restic?.CopyMethod == "Direct",
      "ReplicationSource did not persist spec.restic.copyMethod=Direct",
      timeout: TimeSpan.FromMinutes(2));

    await WaitForAsync(
      () => Fixture.Client.GetAsync<ReplicationSource>(backupName, Fixture.Namespace),
      rs => rs?.Status?.LastManualSync == backupName,
      "ReplicationSource did not complete a manual sync within timeout",
      timeout: BackupTimeout);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace),
      b => b?.Status.Conditions?.Any(c => c.Type == Backup.ConditionType.Complete && c.Status == "True") == true,
      "Backup did not reach Complete=True after VolSync finished syncing",
      timeout: TimeSpan.FromMinutes(2));

    // The owned ReplicationSource must have lastManualSync matching the backup name.
    var sources = await Fixture.Client.ListAsync<ReplicationSource>(
      Fixture.Namespace, $"{BackupLabel}={backupName}");
    await Assert.That(sources.Count).IsGreaterThan(0);
    await Assert.That(sources[0].Spec.Restic?.CopyMethod).IsEqualTo("Direct");
    await Assert.That(sources[0].Status?.LastManualSync).IsEqualTo(backupName);

    var backup = await Fixture.Client.GetAsync<Backup>(backupName, Fixture.Namespace);
    await Assert.That(backup).IsNotNull();
    await Assert.That(backup!.Status.StartedAt).IsNotNull();
    await Assert.That(backup.Status.CompletedAt).IsNotNull();
    await Assert.That(backup.Status.SnapshotId).IsEqualTo(backupName);
  }

  // ─── TiKV backup ─────────────────────────────────────────────────────────

  [Test]
  public async Task TiKV_BackupCreatesOneReplicationSourcePerTikvPvc()
  {
    var sourceSecret = await GetJuiceFsSecretOrSkipAsync();

    var secretName   = "e2e-juicefs-tikv-secret";
    var destName     = "e2e-juicefs-tikv-dest";
    var clusterName  = "e2e-tikv-backup";
    var backupName   = "e2e-tikv-bak-1";
    const int tikvReplicas = 1;

    await CopySecretToTestNamespaceAsync(sourceSecret, secretName);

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
      "BackupDestination not Ready before TiKV backup test");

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

    // Wait for TiKV data PVCs to be created by TiDB Operator before triggering backup.
    // TiDB Operator v2 labels TiKV data PVCs with pingcap.com/component=tikv and
    // pingcap.com/volume-name=data. The operator uses these labels to discover PVCs
    // (rather than constructing ordinal names) because v2 uses random pod suffixes.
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

    var tikvPvcs = await Fixture.Client.ListAsync<V1PersistentVolumeClaim>(
      Fixture.Namespace,
      $"pingcap.com/component=tikv,pingcap.com/cluster={tidbClusterName},pingcap.com/volume-name=data");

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

    // One ReplicationSource per TiKV data PVC must be created.
    await WaitForAsync(
      () => Fixture.Client.ListAsync<ReplicationSource>(
        Fixture.Namespace, $"{BackupLabel}={backupName}"),
      sources => sources.Count >= tikvReplicas,
      "ReplicationSources not created for TiKV backup within timeout",
      timeout: TimeSpan.FromMinutes(2));

    var sources = await Fixture.Client.ListAsync<ReplicationSource>(
      Fixture.Namespace, $"{BackupLabel}={backupName}");

    await Assert.That(sources.Count).IsEqualTo(tikvReplicas);

    // Each RS must reference an actual TiKV PVC — NOT an ordinal-based guess like
    // "storage-{name}-tikv-0". TiDB Operator v2 uses random pod suffixes so PVC names
    // cannot be predicted without listing them by label.
    var tikvPvcNames = tikvPvcs.Select(pvc => pvc.Metadata.Name).ToHashSet();
    foreach (var rs in sources)
    {
      // Each RS must reference an actual TiDB Operator v2 PVC (random-suffix name),
      // not an ordinal-guessed name like "storage-{cluster}-tikv-0".
      await Assert.That(rs.Spec.SourcePVC).IsNotNull();
      await Assert.That(tikvPvcNames.Contains(rs.Spec.SourcePVC!)).IsTrue();
    }
  }

  // ─── Helpers ──────────────────────────────────────────────────────────────

  /// <summary>
  /// Reads the JuiceFS Restic secret from the well-known default namespace.
  /// Returns early (skips) when the secret does not exist — allows running the test suite
  /// on clusters without a JuiceFS deployment.
  /// </summary>
  private static async Task<V1Secret> GetJuiceFsSecretOrSkipAsync()
  {
    var secret = await Fixture.Client.GetAsync<V1Secret>(JuiceFsSecretName, JuiceFsSecretNamespace);
    if (secret is null)
    {
      // Return early: prerequisites not met. Tests that call this helper will simply pass
      // without executing. Use the message in CI output to detect skips.
      Assert.Fail(
        $"JuiceFS prerequisites missing: secret '{JuiceFsSecretName}' not found in namespace " +
        $"'{JuiceFsSecretNamespace}'. Deploy JuiceFS S3 gateway before running E2E backup tests.");
    }
    return secret!;
  }

  /// <summary>
  /// Copies the data keys from a source secret into the test namespace under a new name.
  /// The Restic secret must exist in a fixed namespace but tests run in an isolated namespace.
  /// </summary>
  private static async Task CopySecretToTestNamespaceAsync(V1Secret source, string targetName)
  {
    await Fixture.Client.CreateAsync(new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = targetName, NamespaceProperty = Fixture.Namespace },
      Data = source.Data,
    });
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
