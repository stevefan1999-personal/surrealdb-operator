using FluentAssertions;
using k8s.Models;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SurrealDb.Operator.Controllers;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;
using Xunit;

namespace SurrealDb.Operator.Tests;

public class SurrealDbClusterControllerTests
{
  private readonly IKubernetesClient _client = Substitute.For<IKubernetesClient>();
  private readonly SurrealDbClusterController _controller;

  public SurrealDbClusterControllerTests()
  {
    _controller = new SurrealDbClusterController(
      _client,
      NullLogger<SurrealDbClusterController>.Instance);
  }

  private static SurrealDbCluster MakeCluster(
    string name = "test-cluster",
    string ns = "default",
    Action<SurrealDbCluster.SurrealDbClusterSpec>? configure = null)
  {
    var cluster = new SurrealDbCluster
    {
      ApiVersion = "surrealdb.io/v1alpha1",
      Kind = "SurrealDbCluster",
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Uid = "test-uid-1234",
      },
      Spec = new SurrealDbCluster.SurrealDbClusterSpec(),
      Status = new SurrealDbCluster.SurrealDbClusterStatus(),
    };
    configure?.Invoke(cluster.Spec);
    return cluster;
  }

  [Fact]
  public async Task ReconcileAsync_CreatesDeployment_WhenNoneExists()
  {
    var cluster = MakeCluster();
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);
    _client.GetAsync<V1Deployment>(
      KubernetesExtensions.GetDeploymentName(cluster.Metadata.Name),
      cluster.Metadata.NamespaceProperty,
      Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<V1Deployment>(d => d.Metadata.Name == KubernetesExtensions.GetDeploymentName("test-cluster")),
      Arg.Any<CancellationToken>());
  }

  [Fact]
  public async Task ReconcileAsync_UpdatesDeployment_WhenSpecChanges()
  {
    var cluster = MakeCluster(configure: spec => spec.Surrealdb.Replicas = 3);
    var existingDeployment = new V1Deployment
    {
      Metadata = new V1ObjectMeta { Name = KubernetesExtensions.GetDeploymentName("test-cluster") },
      Spec = new V1DeploymentSpec { Replicas = 1 },
      Status = new V1DeploymentStatus { Replicas = 1, ReadyReplicas = 1 },
    };
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns(new V1ConfigMap { Metadata = new V1ObjectMeta(), Data = new Dictionary<string, string>() });
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns(existingDeployment);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.Received().UpdateAsync(
      Arg.Is<V1Deployment>(d => d.Spec.Replicas == 3),
      Arg.Any<CancellationToken>());
  }

  [Fact]
  public async Task ReconcileAsync_CreatesService_WhenNoneExists()
  {
    var cluster = MakeCluster();
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<V1Service>(s => s.Metadata.Name == KubernetesExtensions.GetServiceName("test-cluster")),
      Arg.Any<CancellationToken>());
  }

  [Fact]
  public async Task ReconcileAsync_CreatesIngress_WhenEnabled()
  {
    var cluster = MakeCluster(configure: spec =>
    {
      spec.Ingress.Enabled = true;
      spec.Ingress.Hosts =
      [
        new SurrealDbCluster.IngressHostSpec { Host = "surrealdb.example.com" },
      ];
    });
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);
    _client.GetAsync<V1Ingress>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Ingress?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<V1Ingress>(i => i.Metadata.Name == KubernetesExtensions.GetIngressName("test-cluster")),
      Arg.Any<CancellationToken>());
  }

  [Fact]
  public async Task ReconcileAsync_DoesNotCreateIngress_WhenDisabled()
  {
    var cluster = MakeCluster(configure: spec => spec.Ingress.Enabled = false);
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.DidNotReceive().CreateAsync(Arg.Any<V1Ingress>(), Arg.Any<CancellationToken>());
  }

  [Fact]
  public async Task ReconcileAsync_ReturnsSuccessWithFiveMinuteRequeue()
  {
    var cluster = MakeCluster();
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);

    var result = await _controller.ReconcileAsync(cluster, CancellationToken.None);

    result.Should().NotBeNull();
    result.RequeueAfter.Should().Be(TimeSpan.FromMinutes(5));
  }

  [Fact]
  public async Task ReconcileAsync_SetsStatusPhaseRunning_WhenAllReplicasReady()
  {
    var cluster = MakeCluster(configure: spec => spec.Surrealdb.Replicas = 1);
    var deployment = new V1Deployment
    {
      Metadata = new V1ObjectMeta { Name = KubernetesExtensions.GetDeploymentName("test-cluster") },
      Spec = new V1DeploymentSpec { Replicas = 1 },
      Status = new V1DeploymentStatus { Replicas = 1, ReadyReplicas = 1 },
    };
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns(deployment);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    cluster.Status.Phase.Should().Be(ClusterPhase.Running);
    cluster.Status.Surrealdb.ReadyReplicas.Should().Be(1);
  }

  [Fact]
  public async Task ReconcileAsync_SetsStatusPhaseProvisioning_WhenReplicasNotReady()
  {
    var cluster = MakeCluster(configure: spec => spec.Surrealdb.Replicas = 3);
    var deployment = new V1Deployment
    {
      Metadata = new V1ObjectMeta { Name = KubernetesExtensions.GetDeploymentName("test-cluster") },
      Spec = new V1DeploymentSpec { Replicas = 3 },
      Status = new V1DeploymentStatus { Replicas = 3, ReadyReplicas = 1 },
    };
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns(deployment);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    cluster.Status.Phase.Should().Be(ClusterPhase.Provisioning);
  }

  [Fact]
  public async Task ReconcileAsync_SetsReadyCondition_WhenAllReplicasReady()
  {
    var cluster = MakeCluster(configure: spec => spec.Surrealdb.Replicas = 1);
    var deployment = new V1Deployment
    {
      Metadata = new V1ObjectMeta { Name = KubernetesExtensions.GetDeploymentName("test-cluster") },
      Spec = new V1DeploymentSpec { Replicas = 1 },
      Status = new V1DeploymentStatus { Replicas = 1, ReadyReplicas = 1 },
    };
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns(deployment);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    cluster.Status.Conditions.Should().NotBeNull();
    cluster.Status.Conditions!
      .Single(c => c.Type == "Ready")
      .Status.Should().Be("True");
  }

  [Fact]
  public async Task ReconcileAsync_CreatesOwnerReferences_OnAllResources()
  {
    var cluster = MakeCluster();
    _client.GetAsync<V1ServiceAccount>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ServiceAccount?)null);
    _client.GetAsync<V1ConfigMap>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1ConfigMap?)null);
    _client.GetAsync<V1Deployment>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Deployment?)null);
    _client.GetAsync<V1Service>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
      .Returns((V1Service?)null);

    await _controller.ReconcileAsync(cluster, CancellationToken.None);

    await _client.Received().CreateAsync(
      Arg.Is<V1Deployment>(d =>
        d.Metadata.OwnerReferences != null &&
        d.Metadata.OwnerReferences.Any(r => r.Name == "test-cluster" && r.Controller == true)),
      Arg.Any<CancellationToken>());

    await _client.Received().CreateAsync(
      Arg.Is<V1Service>(s =>
        s.Metadata.OwnerReferences != null &&
        s.Metadata.OwnerReferences.Any(r => r.Name == "test-cluster" && r.Controller == true)),
      Arg.Any<CancellationToken>());
  }

  [Fact]
  public async Task DeletedAsync_ReturnsSuccess()
  {
    var cluster = MakeCluster();
    var result = await _controller.DeletedAsync(cluster, CancellationToken.None);
    result.Should().NotBeNull();
  }
}
