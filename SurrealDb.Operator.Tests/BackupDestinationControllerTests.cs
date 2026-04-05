using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Controllers;

namespace SurrealDb.Operator.Tests;

public class BackupDestinationControllerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private readonly BackupDestinationController _controller;

  public BackupDestinationControllerTests()
  {
    _controller = new BackupDestinationController(
      _client,
      NullLogger<BackupDestinationController>.Instance);
  }

  private static BackupDestination MakeResticDestination(
    string name = "test-dest",
    string ns = "default",
    string secretName = "restic-secret",
    string? passwordSecretName = null)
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
          RepositorySecretRef = new BackupDestination.SecretRef { Name = secretName },
          PasswordSecretRef = passwordSecretName != null
            ? new BackupDestination.SecretRef { Name = passwordSecretName }
            : null,
        },
      },
      Status = new BackupDestination.BackupDestinationStatus(),
    };

  private static BackupDestination MakeRcloneDestination(
    string name = "test-dest",
    string ns = "default",
    string configSecretName = "rclone-config",
    string destinationPath = "s3:my-bucket/backups")
    => new()
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Rclone,
        Rclone = new BackupDestination.RcloneDestinationSpec
        {
          RcloneConfigSecretRef = new BackupDestination.SecretRef { Name = configSecretName },
          DestinationPath = destinationPath,
        },
      },
      Status = new BackupDestination.BackupDestinationStatus(),
    };

  [Test]
  public async Task ReconcileAsync_SetsReadyTrue_WhenResticSecretExists()
  {
    var dest = MakeResticDestination();
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Secret());

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyFalse_WhenResticSecretMissing()
  {
    var dest = MakeResticDestination();
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((V1Secret?)null);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyFalse_WhenResticSpecMissing()
  {
    var dest = new BackupDestination
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = "test", NamespaceProperty = "default" },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Method = BackupMethod.Restic,
        Restic = null,
      },
      Status = new BackupDestination.BackupDestinationStatus(),
    };

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyFalse_WhenOptionalPasswordSecretMissing()
  {
    var dest = MakeResticDestination(passwordSecretName: "my-password-secret");
    _client.GetAsync<V1Secret>("restic-secret", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Secret());
    _client.GetAsync<V1Secret>("my-password-secret", Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((V1Secret?)null);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyTrue_WhenRcloneConfigSecretExists()
  {
    var dest = MakeRcloneDestination();
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Secret());

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyFalse_WhenRcloneConfigSecretMissing()
  {
    var dest = MakeRcloneDestination();
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((V1Secret?)null);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyFalse_WhenRcloneDestinationPathEmpty()
  {
    var dest = MakeRcloneDestination(destinationPath: "");
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Secret());

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyConditionTrue_WhenResticSecretExists()
  {
    var dest = MakeResticDestination();
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Secret());

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    var condition = dest.Status.Conditions!.Single(c => c.Type == "Ready");
    await Assert.That(condition.Status).IsEqualTo("True");
    await Assert.That(condition.Reason).IsEqualTo("RepositoryAccessible");
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyConditionFalse_WhenSecretMissing()
  {
    var dest = MakeResticDestination();
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns((V1Secret?)null);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    var condition = dest.Status.Conditions!.Single(c => c.Type == "Ready");
    await Assert.That(condition.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("ValidationFailed");
  }

  [Test]
  public async Task ReconcileAsync_CallsUpdateStatusAsync_AfterValidation()
  {
    var dest = MakeResticDestination();
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Secret());

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await _client.Received(1).UpdateStatusAsync(dest, Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_RequeuesAfterFiveMinutes()
  {
    var dest = MakeResticDestination();
    _client.GetAsync<V1Secret>(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(new V1Secret());

    var result = await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(5));
  }

  [Test]
  public async Task DeletedAsync_ReturnsSuccess()
  {
    var dest = MakeResticDestination();
    var result = await _controller.DeletedAsync(dest, CancellationToken.None);
    await Assert.That(result).IsNotNull();
  }
}
