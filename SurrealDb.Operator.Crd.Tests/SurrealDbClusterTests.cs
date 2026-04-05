using System.Reflection;
using k8s.Models;
using KubeOps.Abstractions.Entities.Attributes;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;

namespace SurrealDb.Operator.Crd.Tests;

public class SurrealDbClusterTests
{
  // ── Attribute metadata ──────────────────────────────────────────────

  [Test]
  public async Task SurrealDbCluster_HasCorrectKubernetesEntityAttributes()
  {
    var attr = typeof(SurrealDbCluster).GetCustomAttribute<KubernetesEntityAttribute>();
    await Assert.That(attr).IsNotNull();
    await Assert.That(attr!.Group).IsEqualTo("surrealdb.io");
    await Assert.That(attr.ApiVersion).IsEqualTo("v1alpha1");
    await Assert.That(attr.Kind).IsEqualTo("SurrealDbCluster");
  }

  // ── Instantiation ───────────────────────────────────────────────────

  [Test]
  public async Task SurrealDbCluster_CanBeInstantiatedWithDefaults()
  {
    var cluster = new SurrealDbCluster();
    await Assert.That(cluster).IsNotNull();
  }

  // ── SurrealDbClusterSpec defaults ────────────────────────────────────

  [Test]
  public async Task SurrealDbClusterSpec_MandatoryNestedSpecsAreInitialized()
  {
    var spec = new SurrealDbCluster.SurrealDbClusterSpec();

    await Assert.That(spec.Surrealdb).IsNotNull();
    await Assert.That(spec.Storage).IsNotNull();
    await Assert.That(spec.Service).IsNotNull();
    await Assert.That(spec.ServiceAccount).IsNotNull();
    await Assert.That(spec.UpdateStrategy).IsNotNull();
  }

  [Test]
  public async Task SurrealDbClusterSpec_OptionalFieldsDefaultToNull()
  {
    var spec = new SurrealDbCluster.SurrealDbClusterSpec();

    await Assert.That((object?)spec.NodeSelector).IsNull();
    await Assert.That(spec.Tolerations).IsNull();
    await Assert.That(spec.Affinity).IsNull();
    await Assert.That((object?)spec.PodAnnotations).IsNull();
    await Assert.That(spec.ExtraEnv).IsNull();
    await Assert.That(spec.ExtraVolumes).IsNull();
    await Assert.That(spec.ExtraVolumeMounts).IsNull();
    await Assert.That(spec.InitContainers).IsNull();
    await Assert.That(spec.ExtraContainers).IsNull();
  }

  // ── SurrealDbSpec defaults ───────────────────────────────────────────

  [Test]
  public async Task SurrealDbSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.SurrealDbSpec();

    await Assert.That(spec.Replicas).IsEqualTo(1);
    await Assert.That(spec.Port).IsEqualTo(8000);
    await Assert.That(spec.LogLevel).IsEqualTo("info");
    await Assert.That(spec.Image).IsNotNull();
    await Assert.That(spec.Auth).IsNull();
    await Assert.That(spec.Resources).IsNull();
  }

  // ── ImageSpec defaults ───────────────────────────────────────────────

  [Test]
  public async Task ImageSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.ImageSpec();

    await Assert.That(spec.Repository).IsEqualTo("surrealdb/surrealdb");
    await Assert.That(spec.Tag).IsEqualTo("v3.0.5");
    await Assert.That(spec.PullPolicy).IsEqualTo("IfNotPresent");
  }

  [Test]
  public async Task ImageSpec_FullImageConcatenatesRepositoryAndTag()
  {
    var spec = new SurrealDbCluster.ImageSpec { Repository = "surrealdb/surrealdb", Tag = "v1.5.0" };
    await Assert.That(spec.FullImage).IsEqualTo("surrealdb/surrealdb:v1.5.0");
  }

  // ── StorageSpec defaults ─────────────────────────────────────────────

  [Test]
  public async Task StorageSpec_DefaultsToMemoryBackend()
  {
    var spec = new SurrealDbCluster.StorageSpec();

    await Assert.That(spec.Backend).IsEqualTo(StorageBackend.Memory);
    await Assert.That(spec.Tikv).IsNull();
    await Assert.That(spec.Persistence).IsNull();
  }

  // ── TikvSpec defaults ────────────────────────────────────────────────

  [Test]
  public async Task TikvSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.TikvSpec();

    await Assert.That(spec.PdReplicas).IsEqualTo(3);
    await Assert.That(spec.TikvReplicas).IsEqualTo(3);
    await Assert.That(spec.PdStorage).IsNotNull();
    await Assert.That(spec.TikvStorage).IsNotNull();
    await Assert.That(spec.PdStorage!.Size).IsEqualTo("1Gi");
    await Assert.That(spec.TikvStorage!.Size).IsEqualTo("10Gi");
  }

  // ── PersistenceSpec defaults ──────────────────────────────────────────

  [Test]
  public async Task PersistenceSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.PersistenceSpec();

    await Assert.That(spec.Enabled).IsFalse();
    await Assert.That(spec.Size).IsEqualTo("10Gi");
    await Assert.That(spec.StorageClassName).IsNull();
    await Assert.That(spec.AccessModes).HasCount().EqualTo(1);
    await Assert.That(spec.AccessModes[0]).IsEqualTo("ReadWriteOnce");
  }

  // ── ServiceSpec defaults ─────────────────────────────────────────────

  [Test]
  public async Task ServiceSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.ServiceSpec();

    await Assert.That(spec.Type).IsEqualTo("ClusterIP");
    await Assert.That(spec.Port).IsEqualTo(8000);
  }

  // ── ServiceAccountSpec / UpdateStrategySpec defaults ─────────────────

  [Test]
  public async Task ServiceAccountSpec_HasCorrectDefaults()
  {
    var spec = new SurrealDbCluster.ServiceAccountSpec();

    await Assert.That(spec.Create).IsTrue();
    await Assert.That(spec.Name).IsNull();
  }

  [Test]
  public async Task UpdateStrategySpec_DefaultsToRollingUpdate()
  {
    var spec = new SurrealDbCluster.UpdateStrategySpec();
    await Assert.That(spec.Type).IsEqualTo("RollingUpdate");
  }

  // ── Status types ─────────────────────────────────────────────────────

  [Test]
  public async Task SurrealDbClusterStatus_DefaultsPhaseToPending()
  {
    var status = new SurrealDbCluster.SurrealDbClusterStatus();

    await Assert.That(status.Phase).IsEqualTo(ClusterPhase.Pending);
    await Assert.That(status.Tikv).IsNull();
    await Assert.That(status.Conditions).IsNull();
  }

  [Test]
  public async Task SurrealDbClusterStatus_AcceptsV1Conditions()
  {
    var status = new SurrealDbCluster.SurrealDbClusterStatus
    {
      Phase = ClusterPhase.Running,
      Conditions =
      [
        new() { Type = "Ready",         Status = "True",  Reason = "AllComponentsReady" },
        new() { Type = "TiKVReady",     Status = "True",  Reason = "TiKVHealthy" },
        new() { Type = "BackupHealthy", Status = "True",  Reason = "BackupSucceeded" },
      ]
    };

    await Assert.That(status.Phase).IsEqualTo(ClusterPhase.Running);
    await Assert.That(status.Conditions).HasCount().EqualTo(3);
    await Assert.That(status.Conditions!.Single(c => c.Type == "Ready").Status).IsEqualTo("True");
  }

  [Test]
  public async Task TikvStatus_HasCorrectDefaults()
  {
    var status = new SurrealDbCluster.TikvStatus();

    await Assert.That(status.PdReady).IsFalse();
    await Assert.That(status.TikvReady).IsFalse();
    await Assert.That(status.PdReplicas).IsEqualTo(0);
    await Assert.That(status.TikvReplicas).IsEqualTo(0);
  }

  // ── Enum values ──────────────────────────────────────────────────────

  [Test]
  public async Task ClusterPhase_HasAllExpectedValues()
  {
    var values = Enum.GetValues<ClusterPhase>();
    await Assert.That(values).HasCount().EqualTo(7);
    await Assert.That(values).Contains(ClusterPhase.Pending);
    await Assert.That(values).Contains(ClusterPhase.Provisioning);
    await Assert.That(values).Contains(ClusterPhase.Running);
    await Assert.That(values).Contains(ClusterPhase.Scaling);
    await Assert.That(values).Contains(ClusterPhase.Upgrading);
    await Assert.That(values).Contains(ClusterPhase.Failed);
    await Assert.That(values).Contains(ClusterPhase.Deleting);
  }

  [Test]
  public async Task StorageBackend_HasAllExpectedValues()
  {
    var values = Enum.GetValues<StorageBackend>();
    await Assert.That(values).HasCount().EqualTo(3);
    await Assert.That(values).Contains(StorageBackend.Memory);
    await Assert.That(values).Contains(StorageBackend.TiKV);
    await Assert.That(values).Contains(StorageBackend.RocksDb);
  }

  // ── External type stubs ──────────────────────────────────────────────

  [Test]
  public async Task TikvCluster_HasCorrectKubernetesEntityAttributes()
  {
    var attr = typeof(TikvCluster).GetCustomAttribute<KubernetesEntityAttribute>();
    await Assert.That(attr).IsNotNull();
    await Assert.That(attr!.Group).IsEqualTo("core.pingcap.com");
    await Assert.That(attr.ApiVersion).IsEqualTo("v1alpha1");
    await Assert.That(attr.Kind).IsEqualTo("Cluster");
  }

  [Test]
  public async Task TikvPDGroup_HasCorrectKubernetesEntityAttributes()
  {
    var attr = typeof(TikvPDGroup).GetCustomAttribute<KubernetesEntityAttribute>();
    await Assert.That(attr).IsNotNull();
    await Assert.That(attr!.Group).IsEqualTo("core.pingcap.com");
    await Assert.That(attr.ApiVersion).IsEqualTo("v1alpha1");
    await Assert.That(attr.Kind).IsEqualTo("PDGroup");
  }

  [Test]
  public async Task TikvTiKVGroup_HasCorrectKubernetesEntityAttributes()
  {
    var attr = typeof(TikvTiKVGroup).GetCustomAttribute<KubernetesEntityAttribute>();
    await Assert.That(attr).IsNotNull();
    await Assert.That(attr!.Group).IsEqualTo("core.pingcap.com");
    await Assert.That(attr.ApiVersion).IsEqualTo("v1alpha1");
    await Assert.That(attr.Kind).IsEqualTo("TiKVGroup");
  }

  [Test]
  public async Task TikvPDGroupSpec_DefaultsToThreeReplicas()
  {
    var spec = new TikvPDGroup.PDGroupSpec();
    await Assert.That(spec.Replicas).IsEqualTo(3);
  }

  [Test]
  public async Task TikvTiKVGroupSpec_DefaultsToThreeReplicas()
  {
    var spec = new TikvTiKVGroup.TiKVGroupSpec();
    await Assert.That(spec.Replicas).IsEqualTo(3);
  }

  [Test]
  public async Task ReplicationSource_HasCorrectKubernetesEntityAttributes()
  {
    var attr = typeof(ReplicationSource).GetCustomAttribute<KubernetesEntityAttribute>();
    await Assert.That(attr).IsNotNull();
    await Assert.That(attr!.Group).IsEqualTo("volsync.backube");
    await Assert.That(attr.ApiVersion).IsEqualTo("v1alpha1");
    await Assert.That(attr.Kind).IsEqualTo("ReplicationSource");
  }

  [Test]
  public async Task ReplicationSourceSpec_FieldsDefaultToNull()
  {
    var spec = new ReplicationSource.ReplicationSourceSpec();

    await Assert.That(spec.SourcePVC).IsNull();
    await Assert.That(spec.Trigger).IsNull();
    await Assert.That(spec.Restic).IsNull();
  }
}
