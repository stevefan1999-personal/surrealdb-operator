using System.Text;
using k8s.Models;
using KubeOps.Abstractions.Rbac;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Extensions;
using Microsoft.Extensions.Logging;

namespace SurrealDb.Operator.Controllers;

[EntityRbac(typeof(SurrealDbCluster), Verbs = RbacVerb.All)]
public class SurrealDbClusterController(
  IKubernetesClient client,
  ILogger<SurrealDbClusterController> logger
) : IEntityController<SurrealDbCluster>
{
  private static readonly HttpClient HealthCheckClient = new() { Timeout = TimeSpan.FromSeconds(5) };

  public async Task<ReconciliationResult<SurrealDbCluster>> ReconcileAsync(
    SurrealDbCluster entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var name = entity.Metadata.Name;
    logger.LogInformation("Reconciling SurrealDbCluster {Namespace}/{Name}", ns, name);

    await ReconcileAuthSecret(entity, ct);

    if (entity.Spec.ServiceAccount.Create)
      await ReconcileServiceAccount(entity, ct);

    // When storage backend is TiKV, reconcile the TiDB Operator v2 resources first and gate
    // SurrealDB deployment on TiKV readiness to avoid crash-loop restarts.
    if (entity.Spec.Storage.Backend == StorageBackend.TiKV)
    {
      var tikvResult = await TikvReconciler.ReconcileTikvClusterAsync(client, entity, logger, ct);
      if (!tikvResult.IsReady)
      {
        await UpdateStatus(entity, ct);
        return ReconciliationResult<SurrealDbCluster>.Success(entity, tikvResult.RequeueAfter);
      }
    }

    if (entity.Spec.Storage.Backend == StorageBackend.RocksDb)
      await ReconcilePersistentVolumeClaim(entity, ct);

    await ReconcileConfigMap(entity, ct);
    await ReconcileDeployment(entity, ct);
    await ReconcileService(entity, ct);

    if (entity.Spec.Ingress.Enabled)
      await ReconcileIngress(entity, ct);

    if (entity.Spec.Tls?.Enabled == true)
      await TlsReconciler.ReconcileTlsAsync(client, entity, logger, ct);

    await UpdateStatus(entity, ct);

    return ReconciliationResult<SurrealDbCluster>.Success(entity, TimeSpan.FromMinutes(5));
  }

  public Task<ReconciliationResult<SurrealDbCluster>> DeletedAsync(
    SurrealDbCluster entity, CancellationToken ct)
  {
    logger.LogInformation(
      "SurrealDbCluster {Namespace}/{Name} deleted",
      entity.Metadata.NamespaceProperty,
      entity.Metadata.Name);
    return Task.FromResult(ReconciliationResult<SurrealDbCluster>.Success(entity));
  }

  private async Task ReconcileAuthSecret(SurrealDbCluster entity, CancellationToken ct)
  {
    // When auth is not configured (or rootPasswordSecretRef is absent), auto-generate
    // a root credential Secret following the CNPG pattern: idempotent on subsequent reconciles.
    if (entity.Spec.Surrealdb.Auth?.RootPasswordSecretRef != null)
      return;

    var ns = entity.Metadata.NamespaceProperty;
    var secretName = KubernetesExtensions.GetAuthSecretName(entity.Metadata.Name);

    var existing = await client.GetAsync<V1Secret>(secretName, ns, ct);
    if (existing == null)
    {
      var password = KubernetesExtensions.GenerateRandomPassword(32);
      var secret = new V1Secret
      {
        Metadata = new V1ObjectMeta
        {
          Name = secretName,
          NamespaceProperty = ns,
          Labels = KubernetesExtensions.GetCommonLabels(entity.Metadata.Name, "auth"),
          OwnerReferences = [KubernetesExtensions.CreateOwnerReference(entity)],
        },
        Data = new Dictionary<string, byte[]>
        {
          ["username"] = Encoding.UTF8.GetBytes("root"),
          ["password"] = Encoding.UTF8.GetBytes(password),
        },
      };
      await client.CreateAsync(secret, ct);
      logger.LogInformation("Created auto-generated auth Secret {Name}", secretName);
    }

    // Point auth at the generated secret so downstream reconcilers (env vars, args) pick it up.
    entity.Spec.Surrealdb.Auth ??= new SurrealDbCluster.AuthSpec();
    entity.Spec.Surrealdb.Auth.RootPasswordSecretRef = new SurrealDbCluster.SecretKeyRef
    {
      Name = secretName,
      Key = "password",
    };
  }

  private async Task ReconcileServiceAccount(SurrealDbCluster entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var saName = KubernetesExtensions.GetServiceAccountName(entity.Metadata.Name, entity.Spec.ServiceAccount);
    var labels = KubernetesExtensions.GetCommonLabels(entity.Metadata.Name);

    var existing = await client.GetAsync<V1ServiceAccount>(saName, ns, ct);
    if (existing != null)
      return;

    var sa = new V1ServiceAccount
    {
      Metadata = new V1ObjectMeta
      {
        Name = saName,
        NamespaceProperty = ns,
        Labels = labels,
        OwnerReferences = [KubernetesExtensions.CreateOwnerReference(entity)],
      },
    };
    await client.CreateAsync(sa, ct);
    logger.LogInformation("Created ServiceAccount {Name}", saName);
  }

  private async Task ReconcilePersistentVolumeClaim(SurrealDbCluster entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var persistence = entity.Spec.Storage.Persistence ?? new SurrealDbCluster.PersistenceSpec();

    // User provided an existing PVC — skip auto-creation
    if (!string.IsNullOrEmpty(persistence.ExistingClaimName))
      return;

    var pvcName = $"{entity.Metadata.Name}-data";
    var existing = await client.GetAsync<V1PersistentVolumeClaim>(pvcName, ns, ct);
    if (existing != null)
      return;

    var pvc = new V1PersistentVolumeClaim
    {
      Metadata = new V1ObjectMeta
      {
        Name = pvcName,
        NamespaceProperty = ns,
        Labels = KubernetesExtensions.GetCommonLabels(entity.Metadata.Name),
        OwnerReferences = [KubernetesExtensions.CreateOwnerReference(entity)],
      },
      Spec = new V1PersistentVolumeClaimSpec
      {
        AccessModes = persistence.AccessModes ?? ["ReadWriteOnce"],
        StorageClassName = persistence.StorageClassName,
        Resources = new V1VolumeResourceRequirements
        {
          Requests = new Dictionary<string, ResourceQuantity>
          {
            ["storage"] = new ResourceQuantity(persistence.Size ?? "10Gi"),
          },
        },
      },
    };

    await client.CreateAsync(pvc, ct);
    logger.LogInformation("Created PersistentVolumeClaim {Name}", pvcName);
  }

  private async Task ReconcileConfigMap(SurrealDbCluster entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var cmName = KubernetesExtensions.GetConfigMapName(entity.Metadata.Name);
    var labels = KubernetesExtensions.GetCommonLabels(entity.Metadata.Name, "config");

    var data = new Dictionary<string, string>
    {
      ["log-level"] = entity.Spec.Surrealdb.LogLevel,
      ["storage-backend"] = entity.Spec.Storage.Backend.ToString().ToLowerInvariant(),
      ["port"] = entity.Spec.Surrealdb.Port.ToString(),
    };

    var existing = await client.GetAsync<V1ConfigMap>(cmName, ns, ct);
    if (existing == null)
    {
      var cm = new V1ConfigMap
      {
        Metadata = new V1ObjectMeta
        {
          Name = cmName,
          NamespaceProperty = ns,
          Labels = labels,
          OwnerReferences = [KubernetesExtensions.CreateOwnerReference(entity)],
        },
        Data = data,
      };
      await client.CreateAsync(cm, ct);
      logger.LogInformation("Created ConfigMap {Name}", cmName);
    }
    else
    {
      existing.Data = data;
      await client.UpdateAsync(existing, ct);
    }
  }

  private async Task ReconcileDeployment(SurrealDbCluster entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var depName = KubernetesExtensions.GetDeploymentName(entity.Metadata.Name);
    var labels = KubernetesExtensions.GetCommonLabels(entity.Metadata.Name, "surrealdb");
    var spec = entity.Spec;
    var surrealSpec = spec.Surrealdb;
    var saName = spec.ServiceAccount.Create
      ? KubernetesExtensions.GetServiceAccountName(entity.Metadata.Name, spec.ServiceAccount)
      : "default";

    var envVars = BuildEnvVars(surrealSpec);
    if (spec.ExtraEnv is { Count: > 0 })
      envVars.AddRange(spec.ExtraEnv);

    var volumeMounts = new List<V1VolumeMount>();
    if (spec.Storage.Backend == StorageBackend.RocksDb)
      volumeMounts.Add(new V1VolumeMount { Name = "data", MountPath = "/data" });
    if (spec.Tls?.Enabled == true)
      volumeMounts.Add(new V1VolumeMount { Name = "tls", MountPath = "/etc/surrealdb/tls", ReadOnlyProperty = true });
    if (spec.ExtraVolumeMounts is { Count: > 0 })
      volumeMounts.AddRange(spec.ExtraVolumeMounts);

    var volumes = new List<V1Volume>();
    if (spec.Storage.Backend == StorageBackend.RocksDb && spec.Storage.Persistence is { Enabled: true })
    {
      volumes.Add(new V1Volume
      {
        Name = "data",
        PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource
        {
          ClaimName = spec.Storage.Persistence?.ExistingClaimName ?? $"{entity.Metadata.Name}-data",
        },
      });
    }
    if (spec.Tls?.Enabled == true)
    {
      volumes.Add(new V1Volume
      {
        Name = "tls",
        Secret = new V1SecretVolumeSource
        {
          SecretName = KubernetesExtensions.GetTlsSecretName(entity.Metadata.Name, spec.Tls),
        },
      });
    }
    if (spec.ExtraVolumes is { Count: > 0 })
      volumes.AddRange(spec.ExtraVolumes);

    var container = new V1Container
    {
      Name = "surrealdb",
      Image = surrealSpec.Image.FullImage,
      ImagePullPolicy = surrealSpec.Image.PullPolicy,
      Args = KubernetesExtensions.BuildSurrealDbArgs(spec, entity.Metadata.Name),
      Ports = [new V1ContainerPort { ContainerPort = surrealSpec.Port, Name = "http" }],
      Env = envVars.Count > 0 ? envVars : null,
      VolumeMounts = volumeMounts.Count > 0 ? volumeMounts : null,
      Resources = surrealSpec.Resources,
      SecurityContext = spec.SecurityContext,
      LivenessProbe = new V1Probe
      {
        HttpGet = new V1HTTPGetAction { Path = "/health", Port = surrealSpec.Port, Scheme = spec.Tls?.Enabled == true ? "HTTPS" : "HTTP" },
        InitialDelaySeconds = 15,
        PeriodSeconds = 20,
      },
      ReadinessProbe = new V1Probe
      {
        HttpGet = new V1HTTPGetAction { Path = "/health", Port = surrealSpec.Port, Scheme = spec.Tls?.Enabled == true ? "HTTPS" : "HTTP" },
        InitialDelaySeconds = 5,
        PeriodSeconds = 10,
      },
    };

    var containers = new List<V1Container> { container };
    if (spec.ExtraContainers is { Count: > 0 })
      containers.AddRange(spec.ExtraContainers);

    var podSpec = new V1PodSpec
    {
      ServiceAccountName = saName,
      Containers = containers,
      InitContainers = spec.InitContainers,
      Volumes = volumes.Count > 0 ? volumes : null,
      NodeSelector = spec.NodeSelector,
      Tolerations = spec.Tolerations,
      Affinity = spec.Affinity,
      SecurityContext = spec.PodSecurityContext,
    };

    var podTemplate = new V1PodTemplateSpec
    {
      Metadata = new V1ObjectMeta
      {
        Labels = labels,
        Annotations = spec.PodAnnotations,
      },
      Spec = podSpec,
    };

    var deploymentSpec = new V1DeploymentSpec
    {
      Replicas = surrealSpec.Replicas,
      Selector = new V1LabelSelector { MatchLabels = labels },
      Template = podTemplate,
      Strategy = new V1DeploymentStrategy { Type = spec.UpdateStrategy.Type },
    };

    var existing = await client.GetAsync<V1Deployment>(depName, ns, ct);
    if (existing == null)
    {
      var deployment = new V1Deployment
      {
        Metadata = new V1ObjectMeta
        {
          Name = depName,
          NamespaceProperty = ns,
          Labels = labels,
          OwnerReferences = [KubernetesExtensions.CreateOwnerReference(entity)],
        },
        Spec = deploymentSpec,
      };
      await client.CreateAsync(deployment, ct);
      logger.LogInformation("Created Deployment {Name}", depName);
    }
    else
    {
      existing.Spec = deploymentSpec;
      await client.UpdateAsync(existing, ct);
    }
  }

  private async Task ReconcileService(SurrealDbCluster entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var svcName = KubernetesExtensions.GetServiceName(entity.Metadata.Name);
    var labels = KubernetesExtensions.GetCommonLabels(entity.Metadata.Name, "surrealdb");
    var svcSpec = entity.Spec.Service;

    var existing = await client.GetAsync<V1Service>(svcName, ns, ct);
    if (existing != null)
      return;

    var service = new V1Service
    {
      Metadata = new V1ObjectMeta
      {
        Name = svcName,
        NamespaceProperty = ns,
        Labels = labels,
        OwnerReferences = [KubernetesExtensions.CreateOwnerReference(entity)],
      },
      Spec = new V1ServiceSpec
      {
        Type = svcSpec.Type,
        Selector = labels,
        Ports =
        [
          new V1ServicePort
          {
            Name = "http",
            Port = svcSpec.Port,
            TargetPort = entity.Spec.Surrealdb.Port,
            Protocol = "TCP",
          },
        ],
      },
    };
    await client.CreateAsync(service, ct);
    logger.LogInformation("Created Service {Name}", svcName);
  }

  private async Task ReconcileIngress(SurrealDbCluster entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var ingressName = KubernetesExtensions.GetIngressName(entity.Metadata.Name);
    var labels = KubernetesExtensions.GetCommonLabels(entity.Metadata.Name);
    var ingressSpec = entity.Spec.Ingress;
    var svcName = KubernetesExtensions.GetServiceName(entity.Metadata.Name);
    var svcPort = entity.Spec.Service.Port;

    var rules = ingressSpec.Hosts?
      .Select(h => new V1IngressRule
      {
        Host = h.Host,
        Http = new V1HTTPIngressRuleValue
        {
          Paths = h.Paths
            .Select(p => new V1HTTPIngressPath
            {
              Path = p.Path,
              PathType = p.PathType,
              Backend = new V1IngressBackend
              {
                Service = new V1IngressServiceBackend
                {
                  Name = svcName,
                  Port = new V1ServiceBackendPort { Number = svcPort },
                },
              },
            })
            .ToList(),
        },
      })
      .ToList();

    var k8sIngressSpec = new V1IngressSpec
    {
      IngressClassName = ingressSpec.ClassName,
      Rules = rules,
      Tls = ingressSpec.Tls,
    };

    var annotations = new Dictionary<string, string>();
    if (entity.Spec.Tls?.Enabled == true && entity.Spec.Tls.IssuerRef?.Kind == "ClusterIssuer")
      annotations["cert-manager.io/cluster-issuer"] = entity.Spec.Tls.IssuerRef.Name;

    var existing = await client.GetAsync<V1Ingress>(ingressName, ns, ct);
    if (existing == null)
    {
      var ingress = new V1Ingress
      {
        Metadata = new V1ObjectMeta
        {
          Name = ingressName,
          NamespaceProperty = ns,
          Labels = labels,
          Annotations = annotations.Count > 0 ? annotations : null,
          OwnerReferences = [KubernetesExtensions.CreateOwnerReference(entity)],
        },
        Spec = k8sIngressSpec,
      };
      await client.CreateAsync(ingress, ct);
      logger.LogInformation("Created Ingress {Name}", ingressName);
    }
    else
    {
      existing.Spec = k8sIngressSpec;
      existing.Metadata.Annotations = annotations.Count > 0 ? annotations : null;
      await client.UpdateAsync(existing, ct);
    }
  }

  private async Task UpdateStatus(SurrealDbCluster entity, CancellationToken ct)
  {
    var ns = entity.Metadata.NamespaceProperty;
    var depName = KubernetesExtensions.GetDeploymentName(entity.Metadata.Name);

    var deployment = await client.GetAsync<V1Deployment>(depName, ns, ct);
    var readyReplicas = deployment?.Status?.ReadyReplicas ?? 0;
    var desiredReplicas = entity.Spec.Surrealdb.Replicas;

    entity.Status.Surrealdb = new SurrealDbCluster.SurrealDbReplicaStatus
    {
      Replicas = deployment?.Status?.Replicas ?? 0,
      ReadyReplicas = readyReplicas,
    };

    // Record the auto-generated secret name so users can discover it via kubectl.
    var authSecretName = KubernetesExtensions.GetAuthSecretName(entity.Metadata.Name);
    var authSecret = await client.GetAsync<V1Secret>(authSecretName, ns, ct);
    if (authSecret != null)
      entity.Status.Auth = new SurrealDbCluster.AuthStatus { GeneratedSecretName = authSecretName };

    // TiKV readiness is already reflected in entity.Status.Tikv by TikvReconciler.
    var tikvReady = entity.Spec.Storage.Backend != StorageBackend.TiKV
      || (entity.Status.Tikv?.PdReady == true && entity.Status.Tikv?.TikvReady == true);

    var surrealDbHealthy = await CheckSurrealDbHealthAsync(entity, ct);

    entity.Status.Conditions = ComputeConditions(readyReplicas, desiredReplicas, tikvReady, surrealDbHealthy, DateTime.UtcNow);

    // Re-fetch the current resourceVersion before writing status to avoid 409 Conflict
    // when a concurrent reconcile event already wrote to the resource between our Get and here.
    var fresh = await client.GetAsync<SurrealDbCluster>(entity.Metadata.Name, ns, ct);
    if (fresh != null)
      entity.Metadata.ResourceVersion = fresh.Metadata.ResourceVersion;

    await client.UpdateStatusAsync(entity, ct);
  }

  private static List<V1Condition> ComputeConditions(
    int readyReplicas, int desiredReplicas, bool tikvReady, bool surrealDbHealthy, DateTime now)
  {
    var replicasReady = readyReplicas >= desiredReplicas;
    var ready = replicasReady && tikvReady;
    var progressing = !replicasReady || !tikvReady;
    var degraded = readyReplicas > 0 && readyReplicas < desiredReplicas;

    return
    [
      new V1Condition
      {
        Type = "Ready",
        Status = ready ? "True" : "False",
        Reason = ready ? "AllReplicasReady" : (!tikvReady ? "TiKVNotReady" : "ReplicasNotReady"),
        Message = ready
          ? "All SurrealDB replicas are ready"
          : (!tikvReady
            ? "Waiting for TiKV cluster to be ready"
            : $"Waiting for replicas: {readyReplicas}/{desiredReplicas} ready"),
        LastTransitionTime = now,
      },
      new V1Condition
      {
        Type = "Progressing",
        Status = progressing ? "True" : "False",
        Reason = progressing ? "ReplicasProgressing" : "NewReplicaSetAvailable",
        Message = progressing ? "Deployment is progressing" : "Deployment has minimum availability",
        LastTransitionTime = now,
      },
      new V1Condition
      {
        Type = "Degraded",
        Status = degraded ? "True" : "False",
        Reason = degraded ? "SomeReplicasNotReady" : "AllReplicasReady",
        Message = degraded
          ? $"Some replicas are not ready: {readyReplicas}/{desiredReplicas}"
          : "All replicas are ready",
        LastTransitionTime = now,
      },
      new V1Condition
      {
        Type = "SurrealDBHealthy",
        Status = surrealDbHealthy ? "True" : "False",
        Reason = surrealDbHealthy ? "HealthCheckPassed" : "HealthCheckFailed",
        Message = surrealDbHealthy
          ? "SurrealDB /health endpoint returned 200"
          : "SurrealDB /health endpoint is not reachable or returned non-2xx",
        LastTransitionTime = now,
      },
    ];
  }

  private async Task<bool> CheckSurrealDbHealthAsync(SurrealDbCluster entity, CancellationToken ct)
  {
    var svcName = KubernetesExtensions.GetServiceName(entity.Metadata.Name);
    var ns = entity.Metadata.NamespaceProperty;
    var port = entity.Spec.Surrealdb.Port;
    var url = $"http://{svcName}.{ns}:{port}/health";
    try
    {
      using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      cts.CancelAfter(TimeSpan.FromSeconds(5));
      var response = await HealthCheckClient.GetAsync(url, cts.Token);
      return response.IsSuccessStatusCode;
    }
    catch
    {
      return false;
    }
  }

  private static List<V1EnvVar> BuildEnvVars(SurrealDbCluster.SurrealDbSpec spec)
  {
    var env = new List<V1EnvVar>();

    if (spec.Auth == null)
      return env;

    env.Add(new V1EnvVar { Name = "SURREAL_USER", Value = spec.Auth.RootUsername });

    if (spec.Auth.RootPasswordSecretRef != null)
    {
      env.Add(new V1EnvVar
      {
        Name = "SURREAL_PASS",
        ValueFrom = new V1EnvVarSource
        {
          SecretKeyRef = new V1SecretKeySelector
          {
            Name = spec.Auth.RootPasswordSecretRef.Name,
            Key = spec.Auth.RootPasswordSecretRef.Key,
          },
        },
      });
    }

    return env;
  }
}
