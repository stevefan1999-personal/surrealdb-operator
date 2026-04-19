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
using SurrealDb.Operator.Controllers;

namespace SurrealDb.Operator.Tests;

public class BackupDestinationControllerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private readonly IKubernetes _kubernetes = Substitute.For<IKubernetes>();
  private readonly ICustomObjectsOperations _customObjects = Substitute.For<ICustomObjectsOperations>();
  private readonly BackupDestinationController _controller;

  public BackupDestinationControllerTests()
  {
    _kubernetes.CustomObjects.Returns(_customObjects);
    _controller = new BackupDestinationController(
      _client,
      _kubernetes,
      NullLogger<BackupDestinationController>.Instance);
  }

  private static BackupDestination MakeDestination(
    string name = "test-dest",
    string ns = "default",
    string provider = "aws",
    string bucket = "myjfs",
    string? prefix = null,
    string credSecretName = "juicefs-creds",
    string credSecretKey = "cloud",
    Dictionary<string, string>? config = null)
    => new()
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "BackupDestination",
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
      Spec = new BackupDestination.BackupDestinationSpec
      {
        Provider = provider,
        Bucket = bucket,
        Prefix = prefix,
        CredentialSecretRef = new BackupDestination.CredentialRef
        {
          Name = credSecretName,
          Key = credSecretKey,
        },
        Config = config,
      },
      Status = new BackupDestination.BackupDestinationStatus(),
    };

  private static V1Secret MakeCredSecret(string name = "juicefs-creds", string key = "cloud", string ns = "default")
    => new()
    {
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns },
      Data = new Dictionary<string, byte[]>
      {
        [key] = System.Text.Encoding.UTF8.GetBytes("[default]\naws_access_key_id=admin\naws_secret_access_key=12345678"),
      },
    };

  private static HttpOperationException NotFoundException() =>
    new() { Response = new HttpResponseMessageWrapper(new System.Net.Http.HttpResponseMessage(HttpStatusCode.NotFound), "") };

  private static Task<object> RawObjectAsync() => Task.FromResult<object>(new object());

  /// <summary>Sets up mocks for the happy path: credential secret exists, BSL patch succeeds, BSL phase readable.</summary>
  private void SetupHappyPath(BackupDestination dest, string bslPhase = "Available")
  {
    var ns = dest.Metadata.NamespaceProperty ?? "default";
    var credKey = dest.Spec.CredentialSecretRef.Key;
    var credName = dest.Spec.CredentialSecretRef.Name;
    var bslName = BackupDestinationController.GetBslName(ns, dest.Metadata.Name);
    var mirroredSecretName = BackupDestinationController.GetMirroredSecretName(ns, dest.Metadata.Name);

    // Source credential secret exists.
    _client.GetAsync<V1Secret>(credName, ns, Arg.Any<CancellationToken>())
      .Returns(MakeCredSecret(credName, credKey, ns));

    // Mirrored secret does not exist yet (will be created).
    _client.GetAsync<V1Secret>(mirroredSecretName, "velero", Arg.Any<CancellationToken>())
      .Returns((V1Secret?)null);
    _client.CreateAsync(Arg.Is<V1Secret>(s => s.Metadata.NamespaceProperty == "velero"), Arg.Any<CancellationToken>())
      .Returns(new V1Secret { Metadata = new V1ObjectMeta { Name = mirroredSecretName } });

    // BSL patch via SSA succeeds.
    _customObjects.PatchNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backupstoragelocations", bslName,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    // BSL status read returns bslPhase.
    var statusJson = JsonSerializer.Serialize(new { status = new { phase = bslPhase } });
    _customObjects.GetNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "backupstoragelocations", bslName,
      Arg.Any<CancellationToken>())
      .Returns(_ => Task.FromResult<object>(statusJson));

    // Status patch on our CR succeeds.
    _customObjects.PatchNamespacedCustomObjectStatusAsync(
      Arg.Any<object>(), "surrealdb.io", "v1alpha1", ns, "backupdestinations", dest.Metadata.Name,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    // UpdateAsync for finalizer.
    _client.UpdateAsync(Arg.Any<BackupDestination>(), Arg.Any<CancellationToken>())
      .Returns(dest);
  }

  // ─── Spec validation ──────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_MarksNotReady_WhenBucketIsEmpty()
  {
    var dest = MakeDestination(bucket: "");
    SetupHappyPath(dest); // only partially matters — validation fires first
    _customObjects.PatchNamespacedCustomObjectStatusAsync(
      Arg.Any<object>(), "surrealdb.io", "v1alpha1", Arg.Any<string?>(), "backupdestinations", dest.Metadata.Name,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());
    _client.UpdateAsync(Arg.Any<BackupDestination>(), Arg.Any<CancellationToken>())
      .Returns(dest);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
    var condition = dest.Status.Conditions?.SingleOrDefault(c => c.Type == "Ready");
    await Assert.That(condition).IsNotNull();
    await Assert.That(condition!.Status).IsEqualTo("False");
  }

  [Test]
  public async Task ReconcileAsync_MarksNotReady_WhenCredentialSecretRefNameIsEmpty()
  {
    var dest = MakeDestination(credSecretName: "");
    _customObjects.PatchNamespacedCustomObjectStatusAsync(
      Arg.Any<object>(), "surrealdb.io", "v1alpha1", Arg.Any<string?>(), "backupdestinations", dest.Metadata.Name,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());
    _client.UpdateAsync(Arg.Any<BackupDestination>(), Arg.Any<CancellationToken>())
      .Returns(dest);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_MarksNotReady_WhenCredentialSecretNotFound()
  {
    var dest = MakeDestination();
    _client.GetAsync<V1Secret>("juicefs-creds", "default", Arg.Any<CancellationToken>())
      .Returns((V1Secret?)null);
    _customObjects.PatchNamespacedCustomObjectStatusAsync(
      Arg.Any<object>(), "surrealdb.io", "v1alpha1", "default", "backupdestinations", dest.Metadata.Name,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());
    _client.UpdateAsync(Arg.Any<BackupDestination>(), Arg.Any<CancellationToken>())
      .Returns(dest);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
    var condition = dest.Status.Conditions?.SingleOrDefault(c => c.Type == "Ready");
    await Assert.That(condition).IsNotNull();
    await Assert.That(condition!.Reason).IsEqualTo("CredentialSecretNotFound");
  }

  [Test]
  public async Task ReconcileAsync_MarksNotReady_WhenCredentialKeyMissingFromSecret()
  {
    var dest = MakeDestination(credSecretKey: "missing-key");
    var secret = new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = "juicefs-creds", NamespaceProperty = "default" },
      Data = new Dictionary<string, byte[]> { ["cloud"] = [1, 2, 3] },  // different key
    };
    _client.GetAsync<V1Secret>("juicefs-creds", "default", Arg.Any<CancellationToken>())
      .Returns(secret);
    _customObjects.PatchNamespacedCustomObjectStatusAsync(
      Arg.Any<object>(), "surrealdb.io", "v1alpha1", "default", "backupdestinations", dest.Metadata.Name,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());
    _client.UpdateAsync(Arg.Any<BackupDestination>(), Arg.Any<CancellationToken>())
      .Returns(dest);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
    var condition = dest.Status.Conditions?.SingleOrDefault(c => c.Type == "Ready");
    await Assert.That(condition).IsNotNull();
    await Assert.That(condition!.Reason).IsEqualTo("CredentialKeyNotFound");
  }

  // ─── BSL provisioning ────────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_CreatesMirroredSecret_InVeleroNamespace()
  {
    var dest = MakeDestination();
    SetupHappyPath(dest);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<V1Secret>(s =>
        s.Metadata.NamespaceProperty == "velero" &&
        s.Metadata.Name == BackupDestinationController.GetMirroredSecretName("default", "test-dest")),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_AppliesBsl_InVeleroNamespace()
  {
    var dest = MakeDestination();
    SetupHappyPath(dest);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    var expectedBslName = BackupDestinationController.GetBslName("default", "test-dest");
    await _customObjects.Received().PatchNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backupstoragelocations", expectedBslName,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_BslPatchBody_ContainsProviderAndBucket()
  {
    var dest = MakeDestination(provider: "aws", bucket: "myjfs");
    SetupHappyPath(dest);

    string? capturedJson = null;
    var bslName = BackupDestinationController.GetBslName("default", "test-dest");
    _customObjects.When(c => c.PatchNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backupstoragelocations", bslName,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>()))
      .Do(c =>
      {
        var patch = c.Args()[0] as k8s.Models.V1Patch;
        capturedJson = patch?.Content as string;
      });

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(capturedJson).IsNotNull();
    await Assert.That(capturedJson!).Contains("aws");
    await Assert.That(capturedJson!).Contains("myjfs");
  }

  [Test]
  public async Task ReconcileAsync_BslPatchBody_ContainsConfig_WhenProvided()
  {
    var dest = MakeDestination(config: new Dictionary<string, string>
    {
      ["region"] = "minio",
      ["s3ForcePathStyle"] = "true",
      ["s3Url"] = "http://juicefs-s3-gateway.juicefs:9000",
    });
    SetupHappyPath(dest);

    string? capturedJson = null;
    var bslName = BackupDestinationController.GetBslName("default", "test-dest");
    _customObjects.When(c => c.PatchNamespacedCustomObjectAsync(
      Arg.Any<object>(), "velero.io", "v1", "velero", "backupstoragelocations", bslName,
      Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool?>(),
      Arg.Any<CancellationToken>()))
      .Do(c =>
      {
        var patch = c.Args()[0] as k8s.Models.V1Patch;
        capturedJson = patch?.Content as string;
      });

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(capturedJson!).Contains("minio");
    await Assert.That(capturedJson!).Contains("s3Url");
    await Assert.That(capturedJson!).Contains("juicefs-s3-gateway.juicefs");
  }

  // ─── Status propagation ───────────────────────────────────────────────────

  [Test]
  public async Task ReconcileAsync_SetsBslName_InStatus()
  {
    var dest = MakeDestination();
    SetupHappyPath(dest);

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.BslName).IsEqualTo(
      BackupDestinationController.GetBslName("default", "test-dest"));
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyTrue_WhenBslPhaseIsAvailable()
  {
    var dest = MakeDestination();
    SetupHappyPath(dest, bslPhase: "Available");

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsTrue();
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyFalse_WhenBslPhaseIsUnavailable()
  {
    var dest = MakeDestination();
    SetupHappyPath(dest, bslPhase: "Unavailable");

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(dest.Status.Ready).IsFalse();
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyConditionTrue_WhenBslAvailable()
  {
    var dest = MakeDestination();
    SetupHappyPath(dest, bslPhase: "Available");

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    var condition = dest.Status.Conditions?.SingleOrDefault(c => c.Type == "Ready");
    await Assert.That(condition).IsNotNull();
    await Assert.That(condition!.Status).IsEqualTo("True");
    await Assert.That(condition!.Reason).IsEqualTo("BslAvailable");
  }

  [Test]
  public async Task ReconcileAsync_SetsReadyConditionFalse_WhenBslUnavailable()
  {
    var dest = MakeDestination();
    SetupHappyPath(dest, bslPhase: "Unavailable");

    await _controller.ReconcileAsync(dest, CancellationToken.None);

    var condition = dest.Status.Conditions?.SingleOrDefault(c => c.Type == "Ready");
    await Assert.That(condition).IsNotNull();
    await Assert.That(condition!.Status).IsEqualTo("False");
    await Assert.That(condition!.Reason).IsEqualTo("BslUnavailable");
  }

  [Test]
  public async Task ReconcileAsync_RequeuesAfterOneMinute_WhenBslUnavailable()
  {
    var dest = MakeDestination();
    SetupHappyPath(dest, bslPhase: "Unavailable");

    var result = await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromSeconds(60));
  }

  [Test]
  public async Task ReconcileAsync_RequeuesAfterFiveMinutes_WhenBslAvailable()
  {
    var dest = MakeDestination();
    SetupHappyPath(dest, bslPhase: "Available");

    var result = await _controller.ReconcileAsync(dest, CancellationToken.None);

    await Assert.That(result.RequeueAfter).IsEqualTo(TimeSpan.FromMinutes(5));
  }

  // ─── DeletedAsync ──────────────────────────────────────────────────────────

  [Test]
  public async Task DeletedAsync_DeletesBsl_FromVeleroNamespace()
  {
    var dest = MakeDestination();
    var bslName = BackupDestinationController.GetBslName("default", "test-dest");
    _customObjects.DeleteNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "backupstoragelocations", bslName,
      Arg.Any<k8s.Models.V1DeleteOptions?>(), Arg.Any<int?>(), Arg.Any<bool?>(), Arg.Any<string?>(),
      Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    await _controller.DeletedAsync(dest, CancellationToken.None);

    await _customObjects.Received().DeleteNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "backupstoragelocations", bslName,
      Arg.Any<k8s.Models.V1DeleteOptions?>(), Arg.Any<int?>(), Arg.Any<bool?>(), Arg.Any<string?>(),
      Arg.Any<string?>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task DeletedAsync_DeletesMirroredCredentialSecret_FromVeleroNamespace()
  {
    var dest = MakeDestination();
    var mirroredSecretName = BackupDestinationController.GetMirroredSecretName("default", "test-dest");
    var bslName = BackupDestinationController.GetBslName("default", "test-dest");

    _customObjects.DeleteNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "backupstoragelocations", bslName,
      Arg.Any<k8s.Models.V1DeleteOptions?>(), Arg.Any<int?>(), Arg.Any<bool?>(), Arg.Any<string?>(),
      Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());

    var mirroredSecret = new V1Secret
    {
      Metadata = new V1ObjectMeta { Name = mirroredSecretName, NamespaceProperty = "velero" },
    };
    _client.GetAsync<V1Secret>(mirroredSecretName, "velero", Arg.Any<CancellationToken>())
      .Returns(mirroredSecret);
    _client.DeleteAsync(mirroredSecret, Arg.Any<CancellationToken>())
      .Returns(Task.CompletedTask);

    await _controller.DeletedAsync(dest, CancellationToken.None);

    await _client.Received().DeleteAsync(
      Arg.Is<V1Secret>(s => s.Metadata.Name == mirroredSecretName),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task DeletedAsync_ReturnsSuccess()
  {
    var dest = MakeDestination();
    var bslName = BackupDestinationController.GetBslName("default", "test-dest");
    _customObjects.DeleteNamespacedCustomObjectAsync(
      "velero.io", "v1", "velero", "backupstoragelocations", bslName,
      Arg.Any<k8s.Models.V1DeleteOptions?>(), Arg.Any<int?>(), Arg.Any<bool?>(), Arg.Any<string?>(),
      Arg.Any<string?>(), Arg.Any<CancellationToken>())
      .Returns(_ => RawObjectAsync());
    _client.GetAsync<V1Secret>(
      BackupDestinationController.GetMirroredSecretName("default", "test-dest"),
      "velero", Arg.Any<CancellationToken>())
      .Returns((V1Secret?)null);

    var result = await _controller.DeletedAsync(dest, CancellationToken.None);

    await Assert.That(result).IsNotNull();
  }

  // ─── Name helpers ────────────────────────────────────────────────────────

  [Test]
  public async Task GetBslName_ReturnsExpectedPattern()
  {
    var bslName = BackupDestinationController.GetBslName("mynamespace", "my-dest");
    await Assert.That(bslName).IsEqualTo("mynamespace-my-dest");
  }

  [Test]
  public async Task GetMirroredSecretName_ReturnsExpectedPattern()
  {
    var secretName = BackupDestinationController.GetMirroredSecretName("mynamespace", "my-dest");
    await Assert.That(secretName).IsEqualTo("mynamespace-my-dest-creds");
  }
}
