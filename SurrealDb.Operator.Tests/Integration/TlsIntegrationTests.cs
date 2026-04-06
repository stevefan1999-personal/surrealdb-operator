using System.Diagnostics;
using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using SurrealDb.Operator.Extensions;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// Integration tests for cert-manager TLS provisioning.
/// Requires cert-manager installed on the cluster and a self-signed ClusterIssuer.
/// </summary>
public class TlsIntegrationTests
{
  private static readonly KubernetesOperatorFixture Fixture = new();
  private static readonly TimeSpan ReconcileTimeout = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
  private const string IssuerName = "selfsigned-issuer";

  [Before(Class)]
  public static Task ClassSetup()
  {
    ApplyYaml("""
      apiVersion: cert-manager.io/v1
      kind: ClusterIssuer
      metadata:
        name: selfsigned-issuer
      spec:
        selfSigned: {}
      """);
    return Task.CompletedTask;
  }

  [After(Class)]
  public static Task ClassTeardown()
  {
    Fixture.Dispose();
    return Task.CompletedTask;
  }

  [Test]
  public async Task CreateCluster_WithTlsEnabled_CreatesCertificateCr()
  {
    var name = "inttest-tls-cert";
    await CreateTlsClusterAsync(name);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<Certificate>(name, Fixture.Namespace),
      cert => cert is not null,
      "Certificate CR not created within timeout");

    var cert = await Fixture.Client.GetAsync<Certificate>(name, Fixture.Namespace);
    await Assert.That(cert).IsNotNull();
    await Assert.That(cert!.Metadata.OwnerReferences).IsNotNull();
    await Assert.That(
      cert.Metadata.OwnerReferences!.Any(r => r.Name == name && r.Controller == true)).IsTrue();
  }

  [Test]
  public async Task CreateCluster_WithTlsEnabled_DeploymentHasTlsVolumeMount()
  {
    var name = "inttest-tls-vol";
    var depName = KubernetesExtensions.GetDeploymentName(name);
    await CreateTlsClusterAsync(name);

    await WaitForAsync(
      () => Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace),
      dep => dep is not null,
      "Deployment not created within timeout");

    var dep = await Fixture.Client.GetAsync<V1Deployment>(depName, Fixture.Namespace);
    await Assert.That(dep).IsNotNull();
    var container = dep!.Spec.Template.Spec.Containers.First(c => c.Name == "surrealdb");
    await Assert.That(
      container.VolumeMounts?.Any(vm => vm.MountPath == "/etc/surrealdb/tls")).IsTrue();
  }

  private static async Task CreateTlsClusterAsync(string name)
  {
    await Fixture.Client.CreateAsync(new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = Fixture.Namespace,
      },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec
      {
        Surrealdb = new SurrealDbCluster.SurrealDbSpec { Replicas = 1 },
        Storage = new SurrealDbCluster.StorageSpec { Backend = StorageBackend.Memory },
        Tls = new SurrealDbCluster.TlsSpec
        {
          Enabled = true,
          IssuerRef = new SurrealDbCluster.IssuerRefSpec
          {
            Name = IssuerName,
            Kind = "ClusterIssuer",
          },
        },
      },
    });
  }

  private static void ApplyYaml(string yaml)
  {
    var psi = new ProcessStartInfo("kubectl", "apply -f -")
    {
      RedirectStandardInput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    using var p = Process.Start(psi)!;
    p.StandardInput.Write(yaml);
    p.StandardInput.Close();
    p.WaitForExit();
    if (p.ExitCode != 0)
      throw new InvalidOperationException($"kubectl apply failed: {p.StandardError.ReadToEnd()}");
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
