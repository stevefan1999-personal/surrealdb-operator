using FluentAssertions;
using k8s.Models;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;
using Xunit;

namespace SurrealDb.Operator.Crd.Tests;

public class SurrealDbClusterTests
{
  // ── Attribute metadata ──────────────────────────────────────────────

  [Fact]
  public void SurrealDbCluster_HasCorrectKubernetesEntityAttributes()
  {
    typeof(SurrealDbCluster).Should()
      .BeDecoratedWith<KubernetesEntityAttribute>(a =>
        a.Group == "surrealdb.io" &&
        a.ApiVersion == "v1alpha1" &&
        a.Kind == "SurrealDbCluster");
  }

  // ── Instantiation ───────────────────────────────────────────────────

  [Fact]
  public void SurrealDbCluster_CanBeInstantiatedWithDefaults()
  {
    var cluster = new SurrealDbCluster();
    cluster.Should().NotBeNull();
  }

  // ── SurrealDbClusterSpec defaults ────────────────────────────────────

  [Fact]
  public void SurrealDbClusterSpec_MandatoryNestedSpecsAreInitialized()
  {
    var spec = new SurrealDbCluster.SurrealDbClusterSpec();

    spec.Surrealdb.Should().NotBeNull();
    spec.Storage.Should().NotBeNull();
    spec.Service.Should().NotBeNull();
    spec.ServiceAccount.Should().NotBeNull();
    spec.UpdateStrategy.Should().NotBeNull();
  }

  [Fact]
  public void SurrealDbClusterSpec_OptionalFieldsDefaultToNull()
  {
    var spec = new SurrealDbCluster.SurrealDbClusterSpec();

    spec.Backup.Should().BeNull();
    spec.NodeSelector.Should().BeNull();
    spec.Tolerations.Should().BeNull();
    spec.Affinity.Should().BeNull();
    spec.PodAnnotations.Should().BeNull();
    spec.ExtraEnv.Should().BeNull();
    spec.ExtraVolumes.Should().BeNull();
    spec.ExtraVolumeMounts.Should().BeNull();
    spec.InitContainers.Should().BeNull();
    spec.ExtraContainers.Should().BeNull();
  }

  // ── SurrealDbSpec defaults ───────────────────────────────────────────

  [Fact]
  public void SurrealDbSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.SurrealDbSpec();

    spec.Replicas.Should().Be(1);
    spec.Port.Should().Be(8000);
    spec.LogLevel.Should().Be("info");
    spec.Image.Should().NotBeNull();
    spec.Auth.Should().BeNull();
    spec.Resources.Should().BeNull();
  }

  // ── ImageSpec defaults ───────────────────────────────────────────────

  [Fact]
  public void ImageSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.ImageSpec();

    spec.Repository.Should().Be("surrealdb/surrealdb");
    spec.Tag.Should().Be("latest");
    spec.PullPolicy.Should().Be("IfNotPresent");
  }

  [Fact]
  public void ImageSpec_FullImageConcatenatesRepositoryAndTag()
  {
    var spec = new SurrealDbCluster.ImageSpec { Repository = "surrealdb/surrealdb", Tag = "v1.5.0" };
    spec.FullImage.Should().Be("surrealdb/surrealdb:v1.5.0");
  }

  // ── StorageSpec defaults ─────────────────────────────────────────────

  [Fact]
  public void StorageSpec_DefaultsToMemoryBackend()
  {
    var spec = new SurrealDbCluster.StorageSpec();

    spec.Backend.Should().Be(StorageBackend.Memory);
    spec.Tikv.Should().BeNull();
    spec.Persistence.Should().BeNull();
  }

  // ── TikvSpec defaults ────────────────────────────────────────────────

  [Fact]
  public void TikvSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.TikvSpec();

    spec.PdReplicas.Should().Be(3);
    spec.TikvReplicas.Should().Be(3);
    spec.PdStorage.Should().NotBeNull();
    spec.TikvStorage.Should().NotBeNull();
    spec.PdStorage!.Size.Should().Be("1Gi");
    spec.TikvStorage!.Size.Should().Be("10Gi");
  }

  // ── PersistenceSpec defaults ──────────────────────────────────────────

  [Fact]
  public void PersistenceSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.PersistenceSpec();

    spec.Enabled.Should().BeFalse();
    spec.Size.Should().Be("10Gi");
    spec.StorageClassName.Should().BeNull();
    spec.AccessModes.Should().ContainSingle().Which.Should().Be("ReadWriteOnce");
  }

  // ── ServiceSpec defaults ─────────────────────────────────────────────

  [Fact]
  public void ServiceSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.ServiceSpec();

    spec.Type.Should().Be("ClusterIP");
    spec.Port.Should().Be(8000);
  }

  // ── BackupSpec defaults ──────────────────────────────────────────────

  [Fact]
  public void BackupSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.BackupSpec();

    spec.Enabled.Should().BeFalse();
    spec.Schedule.Should().Be("0 */6 * * *");
    spec.RepositorySecretRef.Should().BeNull();
    spec.Retain.Should().NotBeNull();
    spec.PruneIntervalDays.Should().Be(14);
  }

  [Fact]
  public void RetentionSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.RetentionSpec();

    spec.Hourly.Should().Be(6);
    spec.Daily.Should().Be(5);
    spec.Weekly.Should().Be(4);
    spec.Monthly.Should().Be(2);
    spec.Yearly.Should().Be(1);
  }

  // ── ServiceAccountSpec / UpdateStrategySpec defaults ─────────────────

  [Fact]
  public void ServiceAccountSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.ServiceAccountSpec();

    spec.Create.Should().BeTrue();
    spec.Name.Should().BeNull();
  }

  [Fact]
  public void UpdateStrategySpec_DefaultsToRollingUpdate()
  {
    var spec = new SurrealDbCluster.UpdateStrategySpec();
    spec.Type.Should().Be("RollingUpdate");
  }

  // ── Status types ─────────────────────────────────────────────────────

  [Fact]
  public void SurrealDbClusterStatus_DefaultsPhaseToPending()
  {
    var status = new SurrealDbCluster.SurrealDbClusterStatus();

    status.Phase.Should().Be(ClusterPhase.Pending);
    status.Tikv.Should().BeNull();
    status.Backup.Should().BeNull();
    status.Conditions.Should().BeNull();
  }

  [Fact]
  public void SurrealDbClusterStatus_AcceptsV1Conditions()
  {
    var status = new SurrealDbCluster.SurrealDbClusterStatus
    {
      Phase = ClusterPhase.Running,
      Conditions =
      [
        new() { Type = "Ready",       Status = "True",  Reason = "AllComponentsReady" },
        new() { Type = "TiKVReady",   Status = "True",  Reason = "TiKVHealthy" },
        new() { Type = "BackupHealthy", Status = "True", Reason = "BackupSucceeded" },
      ]
    };

    status.Phase.Should().Be(ClusterPhase.Running);
    status.Conditions.Should().HaveCount(3);
    status.Conditions!.Should().ContainSingle(c => c.Type == "Ready" && c.Status == "True");
  }

  [Fact]
  public void TikvStatus_HasCorrectDefaults()
  {
    var status = new SurrealDbCluster.TikvStatus();

    status.PdReady.Should().BeFalse();
    status.TikvReady.Should().BeFalse();
    status.PdReplicas.Should().Be(0);
    status.TikvReplicas.Should().Be(0);
  }

  // ── Enum values ──────────────────────────────────────────────────────

  [Fact]
  public void ClusterPhase_HasAllExpectedValues()
  {
    Enum.GetValues<ClusterPhase>().Should().BeEquivalentTo(new[]
    {
      ClusterPhase.Pending,
      ClusterPhase.Provisioning,
      ClusterPhase.Running,
      ClusterPhase.Scaling,
      ClusterPhase.Upgrading,
      ClusterPhase.Failed,
      ClusterPhase.Deleting,
    });
  }

  [Fact]
  public void StorageBackend_HasAllExpectedValues()
  {
    Enum.GetValues<StorageBackend>().Should().BeEquivalentTo(new[]
    {
      StorageBackend.Memory,
      StorageBackend.TiKV,
      StorageBackend.RocksDb,
    });
  }

  // ── External type stubs ──────────────────────────────────────────────

  [Fact]
  public void TidbCluster_HasCorrectKubernetesEntityAttributes()
  {
    typeof(TidbCluster).Should()
      .BeDecoratedWith<KubernetesEntityAttribute>(a =>
        a.Group == "pingcap.com" &&
        a.ApiVersion == "v1alpha1" &&
        a.Kind == "TidbCluster");
  }

  [Fact]
  public void TidbClusterSpec_HasCorrectDefaults()
  {
    var spec = new TidbCluster.TidbClusterSpec();

    spec.Pd.Should().BeNull();
    spec.Tikv.Should().BeNull();
  }

  [Fact]
  public void TidbClusterPdSpec_DefaultsToThreeReplicas()
  {
    var spec = new TidbCluster.PdSpec();
    spec.Replicas.Should().Be(3);
  }

  [Fact]
  public void TidbClusterTikvSpec_DefaultsToThreeReplicas()
  {
    var spec = new TidbCluster.TikvSpec();
    spec.Replicas.Should().Be(3);
  }

  [Fact]
  public void ReplicationSource_HasCorrectKubernetesEntityAttributes()
  {
    typeof(ReplicationSource).Should()
      .BeDecoratedWith<KubernetesEntityAttribute>(a =>
        a.Group == "volsync.backube" &&
        a.ApiVersion == "v1alpha1" &&
        a.Kind == "ReplicationSource");
  }

  [Fact]
  public void ReplicationSourceSpec_FieldsDefaultToNull()
  {
    var spec = new ReplicationSource.ReplicationSourceSpec();

    spec.SourcePVC.Should().BeNull();
    spec.Trigger.Should().BeNull();
    spec.Restic.Should().BeNull();
  }
}
