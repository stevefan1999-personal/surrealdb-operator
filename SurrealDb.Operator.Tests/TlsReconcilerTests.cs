using System.Net;
using System.Net.Http;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SurrealDb.Operator.Controllers;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests;

public class TlsReconcilerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();

  private static SurrealDbCluster MakeCluster(
    string name = "test",
    string ns = "default",
    Action<SurrealDbCluster.TlsSpec>? configureTls = null)
  {
    var tls = new SurrealDbCluster.TlsSpec
    {
      Enabled = true,
      IssuerRef = new SurrealDbCluster.IssuerRefSpec { Name = "my-issuer", Kind = "ClusterIssuer" },
    };
    configureTls?.Invoke(tls);
    return new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns, Uid = "uid-1234" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec { Tls = tls },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };
  }

  private static HttpOperationException NotFoundException() =>
    new() { Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.NotFound), "") };

  // TlsReconciler: Certificate CR creation -----------------------------------

  [Test]
  public async Task ReconcileTlsAsync_CreatesCertificate_WithCorrectIssuerRef()
  {
    var cluster = MakeCluster(configureTls: t =>
      t.IssuerRef = new SurrealDbCluster.IssuerRefSpec { Name = "my-cluster-issuer", Kind = "ClusterIssuer" });
    _client.GetAsync<Certificate>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((Certificate?)null);

    await TlsReconciler.ReconcileTlsAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<Certificate>(c =>
        c.Spec.IssuerRef.Name == "my-cluster-issuer" &&
        c.Spec.IssuerRef.Kind == "ClusterIssuer"),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTlsAsync_UsesFqdn_AsDefaultDnsName()
  {
    var cluster = MakeCluster(name: "mydb", ns: "prod");
    _client.GetAsync<Certificate>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((Certificate?)null);

    await TlsReconciler.ReconcileTlsAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<Certificate>(c =>
        c.Spec.DnsNames != null &&
        c.Spec.DnsNames.Contains("mydb-surrealdb.prod.svc.cluster.local")),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileTlsAsync_Certificate_HasOwnerReference()
  {
    var cluster = MakeCluster(name: "my-cluster");
    _client.GetAsync<Certificate>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((Certificate?)null);

    await TlsReconciler.ReconcileTlsAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<Certificate>(c =>
        c.Metadata.OwnerReferences != null &&
        c.Metadata.OwnerReferences.Any(r => r.Name == "my-cluster" && r.Controller == true)),
      Arg.Any<CancellationToken>());
  }

  // TlsReconciler: error conditions ------------------------------------------

  [Test]
  public async Task ReconcileTlsAsync_SetsTlsReadyFalse_WithCertManagerNotInstalledReason()
  {
    var cluster = MakeCluster();
    _client.GetAsync<Certificate>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Throws(NotFoundException());

    var result = await TlsReconciler.ReconcileTlsAsync(_client, cluster, NullLogger.Instance, CancellationToken.None);

    await Assert.That(result.IsReady).IsEqualTo(false);
    var condition = cluster.Status.Conditions!.Single(c => c.Type == "TLSReady");
    await Assert.That(condition.Status).IsEqualTo("False");
    await Assert.That(condition.Reason).IsEqualTo("CertManagerNotInstalled");
  }

  // KubernetesExtensions: BuildSurrealDbArgs ---------------------------------

  [Test]
  public async Task BuildSurrealDbArgs_IncludesTlsArgs_WhenTlsEnabled()
  {
    var spec = new SurrealDbCluster.SurrealDbClusterSpec
    {
      Tls = new SurrealDbCluster.TlsSpec { Enabled = true },
    };

    var args = KubernetesExtensions.BuildSurrealDbArgs(spec, "test");

    await Assert.That(args.Contains("--web-crt")).IsTrue();
    await Assert.That(args.Contains("/etc/surrealdb/tls/tls.crt")).IsTrue();
    await Assert.That(args.Contains("--web-key")).IsTrue();
    await Assert.That(args.Contains("/etc/surrealdb/tls/tls.key")).IsTrue();
  }

  [Test]
  public async Task BuildSurrealDbArgs_DoesNotIncludeTlsArgs_WhenTlsDisabled()
  {
    var spec = new SurrealDbCluster.SurrealDbClusterSpec
    {
      Tls = new SurrealDbCluster.TlsSpec { Enabled = false },
    };

    var args = KubernetesExtensions.BuildSurrealDbArgs(spec, "test");

    await Assert.That(args.Contains("--web-crt")).IsEqualTo(false);
    await Assert.That(args.Contains("--web-key")).IsEqualTo(false);
  }

  // Controller: TLS integration tests ----------------------------------------

  private SurrealDbClusterController MakeController() =>
    new(_client, NullLogger<SurrealDbClusterController>.Instance);

  private void SetupEmptyCluster()
  {
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);
    _client.GetAsync<Certificate>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((Certificate?)null);
  }

  [Test]
  public async Task ReconcileAsync_DoesNotCreateCertificate_WhenTlsNotEnabled()
  {
    var cluster = new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = "test", NamespaceProperty = "default", Uid = "uid-1234" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec(),
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };
    SetupEmptyCluster();

    await MakeController().ReconcileAsync(cluster, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(Arg.Any<Certificate>(), Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_DeploymentHasTlsVolumeMount_WhenTlsEnabled()
  {
    var cluster = new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = "test", NamespaceProperty = "default", Uid = "uid-1234" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Tls = new SurrealDbCluster.TlsSpec
        {
          Enabled = true,
          IssuerRef = new SurrealDbCluster.IssuerRefSpec { Name = "my-issuer", Kind = "ClusterIssuer" },
        },
      },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };
    SetupEmptyCluster();

    await MakeController().ReconcileAsync(cluster, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<V1Deployment>(d =>
        d.Spec.Template.Spec.Containers[0].VolumeMounts != null &&
        d.Spec.Template.Spec.Containers[0].VolumeMounts!.Any(vm => vm.MountPath == "/etc/surrealdb/tls")),
      Arg.Any<CancellationToken>());
  }

  [Test]
  public async Task ReconcileAsync_IngressHasCertManagerAnnotation_WhenTlsAndIngressEnabled()
  {
    var cluster = new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta { Name = "test", NamespaceProperty = "default", Uid = "uid-1234" },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Tls = new SurrealDbCluster.TlsSpec
        {
          Enabled = true,
          IssuerRef = new SurrealDbCluster.IssuerRefSpec { Name = "my-issuer", Kind = "ClusterIssuer" },
        },
        Ingress = new SurrealDbCluster.IngressSpec
        {
          Enabled = true,
          Hosts = [new SurrealDbCluster.IngressHostSpec { Host = "surrealdb.example.com" }],
        },
      },
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };
    SetupEmptyCluster();
    _client.GetAsync<V1Ingress>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Ingress?)null);

    await MakeController().ReconcileAsync(cluster, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<V1Ingress>(i =>
        i.Metadata.Annotations != null &&
        i.Metadata.Annotations.ContainsKey("cert-manager.io/cluster-issuer") &&
        i.Metadata.Annotations["cert-manager.io/cluster-issuer"] == "my-issuer"),
      Arg.Any<CancellationToken>());
  }
}
