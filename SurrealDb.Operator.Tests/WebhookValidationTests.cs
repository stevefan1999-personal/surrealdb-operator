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
using SurrealDb.Operator.Webhooks;

namespace SurrealDb.Operator.Tests;

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

file static class WebhookTestHelpers
{
  public static HttpOperationException NotFound404() =>
    new() { Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.NotFound), "") };

  // Simulate CRD absent: GetAsync throws 404
  public static void SetupCrdAbsent<T>(IKubernetesClient client)
    where T : class, k8s.IKubernetesObject<V1ObjectMeta>
    => client.GetAsync<T>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
             .ThrowsAsync(NotFound404());

  // Simulate CRD present: GetAsync returns null (object not found, API group registered)
  public static void SetupCrdPresent<T>(IKubernetesClient client)
    where T : class, k8s.IKubernetesObject<V1ObjectMeta>
    => client.GetAsync<T>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
             .Returns((T?)null);
}

// ---------------------------------------------------------------------------
// SurrealDbClusterValidationWebhook tests
// ---------------------------------------------------------------------------

public class SurrealDbClusterValidationWebhookTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private SurrealDbClusterValidationWebhook Webhook() =>
    new(_client, NullLogger<SurrealDbClusterValidationWebhook>.Instance);

  private static SurrealDbCluster MakeCluster(StorageBackend backend = StorageBackend.Memory,
    SurrealDbCluster.TlsSpec? tls = null) =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = "test", NamespaceProperty = "default" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Storage = new SurrealDbCluster.StorageSpec { Backend = backend },
        Tls = tls,
      },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };

  [Test]
  public async Task CreateAsync_Allows_TikvBackend_WhenTiDBOperatorInstalled()
  {
    WebhookTestHelpers.SetupCrdPresent<TidbCluster>(_client);
    var result = await Webhook().CreateAsync(MakeCluster(StorageBackend.TiKV), false, default);
    await Assert.That(result.Valid).IsTrue();
  }

  [Test]
  public async Task CreateAsync_Denies_TikvBackend_WhenTiDBOperatorAbsent()
  {
    WebhookTestHelpers.SetupCrdAbsent<TidbCluster>(_client);
    var result = await Webhook().CreateAsync(MakeCluster(StorageBackend.TiKV), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task UpdateAsync_Denies_TikvBackend_WhenTiDBOperatorAbsent()
  {
    WebhookTestHelpers.SetupCrdAbsent<TidbCluster>(_client);
    var cluster = MakeCluster(StorageBackend.TiKV);
    var result = await Webhook().UpdateAsync(cluster, cluster, false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Allows_MemoryBackend_WithoutCrdChecks()
  {
    // no client setup needed — memory backend skips all CRD probes
    var result = await Webhook().CreateAsync(MakeCluster(StorageBackend.Memory), false, default);
    await Assert.That(result.Valid).IsTrue();
  }

  [Test]
  public async Task CreateAsync_Allows_TlsWithIssuerRef_WhenCertManagerInstalled()
  {
    WebhookTestHelpers.SetupCrdPresent<Certificate>(_client);
    var tls = new SurrealDbCluster.TlsSpec
    {
      Enabled = true,
      IssuerRef = new SurrealDbCluster.IssuerRefSpec { Name = "my-issuer", Kind = "ClusterIssuer" },
    };
    var result = await Webhook().CreateAsync(MakeCluster(StorageBackend.Memory, tls), false, default);
    await Assert.That(result.Valid).IsTrue();
  }

  [Test]
  public async Task CreateAsync_Denies_TlsWithIssuerRef_WhenCertManagerAbsent()
  {
    WebhookTestHelpers.SetupCrdAbsent<Certificate>(_client);
    var tls = new SurrealDbCluster.TlsSpec
    {
      Enabled = true,
      IssuerRef = new SurrealDbCluster.IssuerRefSpec { Name = "my-issuer", Kind = "ClusterIssuer" },
    };
    var result = await Webhook().CreateAsync(MakeCluster(StorageBackend.Memory, tls), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Allows_TlsEnabled_WithoutIssuerRef()
  {
    // No issuerRef → no cert-manager probe needed
    var tls = new SurrealDbCluster.TlsSpec { Enabled = true, IssuerRef = null };
    var result = await Webhook().CreateAsync(MakeCluster(StorageBackend.Memory, tls), false, default);
    await Assert.That(result.Valid).IsTrue();
  }
}

// ---------------------------------------------------------------------------
// BackupDestinationValidationWebhook tests
// ---------------------------------------------------------------------------

public class BackupDestinationValidationWebhookTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private BackupDestinationValidationWebhook Webhook() =>
    new(_client, NullLogger<BackupDestinationValidationWebhook>.Instance);

  private static BackupDestination MakeResticDestination(string repoSecret = "repo-secret",
    string? passSecret = null) =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = "dest", NamespaceProperty = "default" },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Restic,
        Restic = new BackupDestination.ResticDestinationSpec
        {
          RepositorySecretRef = new BackupDestination.SecretRef { Name = repoSecret },
          PasswordSecretRef = passSecret != null
            ? new BackupDestination.SecretRef { Name = passSecret }
            : null,
        },
      },
      Status = new BackupDestination.BackupDestinationStatus(),
    };

  private static BackupDestination MakeRcloneDestination(string configSecret = "rclone-cfg",
    string path = "s3:bucket/path") =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = "dest", NamespaceProperty = "default" },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Rclone,
        Rclone = new BackupDestination.RcloneDestinationSpec
        {
          RcloneConfigSecretRef = new BackupDestination.SecretRef { Name = configSecret },
          DestinationPath = path,
        },
      },
      Status = new BackupDestination.BackupDestinationStatus(),
    };

  [Test]
  public async Task CreateAsync_Allows_Restic_WhenRepoSecretExists()
  {
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(new V1Secret());
    var result = await Webhook().CreateAsync(MakeResticDestination(), false, default);
    await Assert.That(result.Valid).IsTrue();
  }

  [Test]
  public async Task CreateAsync_Denies_Restic_WhenRepoSecretMissing()
  {
    _client.GetAsync<V1Secret>("repo-secret", Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns((V1Secret?)null);
    var result = await Webhook().CreateAsync(MakeResticDestination("repo-secret"), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Denies_Restic_WhenResticSpecNull()
  {
    var dest = new BackupDestination
    {
      Metadata = new V1ObjectMeta { Name = "dest", NamespaceProperty = "default" },
      Spec = new BackupDestination.BackupDestinationSpec { Method = BackupMethod.Restic, Restic = null },
      Status = new BackupDestination.BackupDestinationStatus(),
    };
    var result = await Webhook().CreateAsync(dest, false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Allows_Restic_WithOptionalPassSecret()
  {
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(new V1Secret());
    var result = await Webhook().CreateAsync(MakeResticDestination("repo", "pass"), false, default);
    await Assert.That(result.Valid).IsTrue();
  }

  [Test]
  public async Task CreateAsync_Denies_Restic_WhenOptionalPassSecretMissing()
  {
    _client.GetAsync<V1Secret>("repo", Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(new V1Secret());
    _client.GetAsync<V1Secret>("pass", Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns((V1Secret?)null);
    var result = await Webhook().CreateAsync(MakeResticDestination("repo", "pass"), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Allows_Rclone_WhenConfigSecretExists()
  {
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(new V1Secret());
    var result = await Webhook().CreateAsync(MakeRcloneDestination(), false, default);
    await Assert.That(result.Valid).IsTrue();
  }

  [Test]
  public async Task CreateAsync_Denies_Rclone_WhenConfigSecretMissing()
  {
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns((V1Secret?)null);
    var result = await Webhook().CreateAsync(MakeRcloneDestination(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Denies_Rclone_WhenDestinationPathEmpty()
  {
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(new V1Secret());
    var result = await Webhook().CreateAsync(MakeRcloneDestination(path: ""), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task UpdateAsync_DelegatesToSameValidation()
  {
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(new V1Secret());
    var dest = MakeResticDestination();
    var result = await Webhook().UpdateAsync(dest, dest, false, default);
    await Assert.That(result.Valid).IsTrue();
  }
}

// ---------------------------------------------------------------------------
// BackupValidationWebhook tests
// ---------------------------------------------------------------------------

public class BackupValidationWebhookTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private BackupValidationWebhook Webhook() =>
    new(_client, NullLogger<BackupValidationWebhook>.Instance);

  private static Backup MakeBackup(string clusterName = "cluster", string destName = "dest",
    string ns = "default") =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = "backup", NamespaceProperty = ns },
      Spec = new Backup.BackupSpec
      {
        ClusterRef = new Backup.ResourceRef { Name = clusterName },
        DestinationRef = new Backup.ResourceRef { Name = destName },
      },
      Status = new Backup.BackupStatus(),
    };

  private static SurrealDbCluster MakeCluster(StorageBackend backend = StorageBackend.RocksDb) =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = "cluster", NamespaceProperty = "default" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Storage = new SurrealDbCluster.StorageSpec { Backend = backend },
      },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };

  private static BackupDestination ReadyDestination(string name = "dest") =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = "default" },
      Spec = new BackupDestination.BackupDestinationSpec(),
      Status = new BackupDestination.BackupDestinationStatus { Ready = true },
    };

  [Test]
  public async Task CreateAsync_Denies_WhenVolSyncNotInstalled()
  {
    WebhookTestHelpers.SetupCrdAbsent<ReplicationSource>(_client);
    var result = await Webhook().CreateAsync(MakeBackup(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Denies_WhenBackupDestinationNotFound()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns((BackupDestination?)null);
    var result = await Webhook().CreateAsync(MakeBackup(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Denies_WhenBackupDestinationNotReady()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    var notReady = ReadyDestination();
    notReady.Status.Ready = false;
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(notReady);
    var result = await Webhook().CreateAsync(MakeBackup(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Denies_WhenClusterNotFound()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(ReadyDestination());
    _client.GetAsync<SurrealDbCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns((SurrealDbCluster?)null);
    var result = await Webhook().CreateAsync(MakeBackup(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Denies_MemoryBackend()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(ReadyDestination());
    _client.GetAsync<SurrealDbCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(MakeCluster(StorageBackend.Memory));
    var result = await Webhook().CreateAsync(MakeBackup(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Allows_RocksDbBackend()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(ReadyDestination());
    _client.GetAsync<SurrealDbCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(MakeCluster(StorageBackend.RocksDb));
    var result = await Webhook().CreateAsync(MakeBackup(), false, default);
    await Assert.That(result.Valid).IsTrue();
  }

  [Test]
  public async Task CreateAsync_Allows_TikvBackend()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(ReadyDestination());
    _client.GetAsync<SurrealDbCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(MakeCluster(StorageBackend.TiKV));
    var result = await Webhook().CreateAsync(MakeBackup(), false, default);
    await Assert.That(result.Valid).IsTrue();
  }
}

// ---------------------------------------------------------------------------
// BackupScheduleValidationWebhook tests
// ---------------------------------------------------------------------------

public class BackupScheduleValidationWebhookTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private BackupScheduleValidationWebhook Webhook() =>
    new(_client, NullLogger<BackupScheduleValidationWebhook>.Instance);

  private static BackupSchedule MakeSchedule(string ns = "default") =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = "sched", NamespaceProperty = ns },
      Spec = new BackupSchedule.BackupScheduleSpec
      {
        ClusterRef = new BackupSchedule.ResourceRef { Name = "cluster" },
        DestinationRef = new BackupSchedule.ResourceRef { Name = "dest" },
        Schedule = "0 2 * * *",
      },
      Status = new BackupSchedule.BackupScheduleStatus(),
    };

  private static BackupDestination ReadyDestination() =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = "dest", NamespaceProperty = "default" },
      Spec = new BackupDestination.BackupDestinationSpec(),
      Status = new BackupDestination.BackupDestinationStatus { Ready = true },
    };

  private static SurrealDbCluster MakeCluster() =>
    new()
    {
      Metadata = new V1ObjectMeta { Name = "cluster", NamespaceProperty = "default" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec(),
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };

  [Test]
  public async Task CreateAsync_Denies_WhenVolSyncNotInstalled()
  {
    WebhookTestHelpers.SetupCrdAbsent<ReplicationSource>(_client);
    var result = await Webhook().CreateAsync(MakeSchedule(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Denies_WhenBackupDestinationNotFound()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns((BackupDestination?)null);
    var result = await Webhook().CreateAsync(MakeSchedule(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Denies_WhenBackupDestinationNotReady()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    var notReady = ReadyDestination();
    notReady.Status.Ready = false;
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(notReady);
    var result = await Webhook().CreateAsync(MakeSchedule(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Denies_WhenClusterNotFound()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(ReadyDestination());
    _client.GetAsync<SurrealDbCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns((SurrealDbCluster?)null);
    var result = await Webhook().CreateAsync(MakeSchedule(), false, default);
    await Assert.That(result.Valid).IsFalse();
  }

  [Test]
  public async Task CreateAsync_Allows_ValidSchedule()
  {
    WebhookTestHelpers.SetupCrdPresent<ReplicationSource>(_client);
    _client.GetAsync<BackupDestination>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(ReadyDestination());
    _client.GetAsync<SurrealDbCluster>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
           .Returns(MakeCluster());
    var result = await Webhook().CreateAsync(MakeSchedule(), false, default);
    await Assert.That(result.Valid).IsTrue();
  }
}
