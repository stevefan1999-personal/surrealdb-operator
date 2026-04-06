using System.Text.Json.Serialization;
using Newtonsoft.Json;
using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd;

[KubernetesEntity(Group = "surrealdb.io", ApiVersion = "v1alpha1", Kind = "SurrealDbCluster")]
[EntityScope(EntityScope.Namespaced)]
public partial class SurrealDbCluster : CustomKubernetesEntity<SurrealDbCluster.SurrealDbClusterSpec, SurrealDbCluster.SurrealDbClusterStatus>
{
  public class SurrealDbClusterSpec
  {
    /// <summary>SurrealDB server configuration.</summary>
    public SurrealDbSpec Surrealdb { get; set; } = new();

    /// <summary>Storage backend configuration.</summary>
    public StorageSpec Storage { get; set; } = new();

    /// <summary>Kubernetes Service configuration.</summary>
    public ServiceSpec Service { get; set; } = new();

    /// <summary>Ingress configuration.</summary>
    public IngressSpec Ingress { get; set; } = new();

    /// <summary>TLS certificate configuration (cert-manager integration).</summary>
    public TlsSpec? Tls { get; set; }

    /// <summary>Node selector for pod scheduling.</summary>
    public Dictionary<string, string>? NodeSelector { get; set; }

    /// <summary>Tolerations for pod scheduling.</summary>
    public List<V1Toleration>? Tolerations { get; set; }

    /// <summary>Affinity rules for pod scheduling.</summary>
    public V1Affinity? Affinity { get; set; }

    /// <summary>Additional annotations applied to SurrealDB pods.</summary>
    public Dictionary<string, string>? PodAnnotations { get; set; }

    /// <summary>Security context applied at the pod level.</summary>
    public V1PodSecurityContext? PodSecurityContext { get; set; }

    /// <summary>Security context applied to the SurrealDB container.</summary>
    public V1SecurityContext? SecurityContext { get; set; }

    /// <summary>Additional environment variables injected into the SurrealDB container.</summary>
    public List<V1EnvVar>? ExtraEnv { get; set; }

    /// <summary>Additional volumes mounted in the pod.</summary>
    public List<V1Volume>? ExtraVolumes { get; set; }

    /// <summary>Additional volume mounts in the SurrealDB container.</summary>
    public List<V1VolumeMount>? ExtraVolumeMounts { get; set; }

    /// <summary>Init containers run before SurrealDB starts.</summary>
    public List<V1Container>? InitContainers { get; set; }

    /// <summary>Sidecar containers run alongside SurrealDB.</summary>
    public List<V1Container>? ExtraContainers { get; set; }

    /// <summary>ServiceAccount configuration.</summary>
    public ServiceAccountSpec ServiceAccount { get; set; } = new();

    /// <summary>Deployment update strategy.</summary>
    public UpdateStrategySpec UpdateStrategy { get; set; } = new();
  }

  public class SurrealDbSpec
  {
    /// <summary>Number of SurrealDB replicas. Only meaningful with TiKV backend.</summary>
    public int Replicas { get; set; } = 1;

    /// <summary>Container image configuration.</summary>
    public ImageSpec Image { get; set; } = new();

    /// <summary>HTTP/WebSocket API port.</summary>
    public int Port { get; set; } = 8000;

    /// <summary>SurrealDB log level (error, warn, info, debug, trace).</summary>
    public string LogLevel { get; set; } = "info";

    /// <summary>Root user authentication configuration.</summary>
    public AuthSpec? Auth { get; set; }

    /// <summary>Compute resource requests and limits for the SurrealDB container.</summary>
    public V1ResourceRequirements? Resources { get; set; }
  }

  public class ImageSpec
  {
    public string Repository { get; set; } = "surrealdb/surrealdb";
    public string Tag { get; set; } = "v3.0.5";
    public string PullPolicy { get; set; } = "IfNotPresent";

    public string FullImage => $"{Repository}:{Tag}";
  }

  public class AuthSpec
  {
    /// <summary>Root username. Defaults to "root" if not specified.</summary>
    public string RootUsername { get; set; } = "root";

    /// <summary>Reference to a secret containing the root password.</summary>
    public SecretKeyRef? RootPasswordSecretRef { get; set; }
  }

  public class SecretKeyRef
  {
    public string Name { get; set; } = "";
    public string Key { get; set; } = "password";
  }

  public class StorageSpec
  {
    /// <summary>Storage backend: memory, tikv, or rocksdb.</summary>
    public StorageBackend Backend { get; set; } = StorageBackend.Memory;

    /// <summary>TiKV cluster configuration. Required when backend is tikv.</summary>
    public TikvSpec? Tikv { get; set; }

    /// <summary>Persistent volume configuration for rocksdb backend.</summary>
    public PersistenceSpec? Persistence { get; set; }
  }

  public class TikvSpec
  {
    /// <summary>TiKV cluster version (e.g. "v8.5.0").</summary>
    public string Version { get; set; } = "v8.5.0";

    /// <summary>Number of PD (Placement Driver) replicas. Should be an odd number.</summary>
    public int PdReplicas { get; set; } = 3;

    /// <summary>Number of TiKV storage replicas.</summary>
    public int TikvReplicas { get; set; } = 3;

    /// <summary>Storage configuration for PD nodes.</summary>
    public StorageVolumeSpec PdStorage { get; set; } = new() { Size = "1Gi" };

    /// <summary>Storage configuration for TiKV nodes.</summary>
    public StorageVolumeSpec TikvStorage { get; set; } = new() { Size = "10Gi" };
  }

  public class StorageVolumeSpec
  {
    public string? StorageClassName { get; set; }
    public string Size { get; set; } = "10Gi";
  }

  public class PersistenceSpec
  {
    public bool Enabled { get; set; }

    /// <summary>Name of an existing PVC to use. When set, the operator skips PVC creation
    /// and mounts this claim directly. When null, the operator auto-creates "{cluster}-data".</summary>
    public string? ExistingClaimName { get; set; }

    public string? StorageClassName { get; set; }
    public string Size { get; set; } = "10Gi";
    public List<string> AccessModes { get; set; } = ["ReadWriteOnce"];
  }

  public class ServiceSpec
  {
    /// <summary>Service type: ClusterIP, NodePort, or LoadBalancer.</summary>
    public string Type { get; set; } = "ClusterIP";

    public int Port { get; set; } = 8000;
  }

  public class IngressSpec
  {
    public bool Enabled { get; set; }
    public string? ClassName { get; set; }
    public List<IngressHostSpec>? Hosts { get; set; }
    public List<V1IngressTLS>? Tls { get; set; }
  }

  public class IngressHostSpec
  {
    public string? Host { get; set; }
    public List<IngressPathSpec> Paths { get; set; } = [new()];
  }

  public class IngressPathSpec
  {
    public string Path { get; set; } = "/";
    public string PathType { get; set; } = "Prefix";
  }

  public class ServiceAccountSpec
  {
    public bool Create { get; set; } = true;

    /// <summary>Name of the ServiceAccount. Defaults to the cluster name if empty.</summary>
    public string? Name { get; set; }
  }

  public class UpdateStrategySpec
  {
    public string Type { get; set; } = "RollingUpdate";
  }

  public class TlsSpec
  {
    /// <summary>Enable TLS for the SurrealDB HTTP/WebSocket port.</summary>
    public bool Enabled { get; set; }

    /// <summary>Reference to a cert-manager Issuer or ClusterIssuer. When set, the operator
    /// creates a Certificate CR and cert-manager provisions the TLS Secret automatically.</summary>
    public IssuerRefSpec? IssuerRef { get; set; }

    /// <summary>Name of the Secret containing tls.crt and tls.key. When IssuerRef is absent,
    /// this Secret is assumed to be pre-existing (BYO certificate mode).</summary>
    public string? SecretName { get; set; }

    /// <summary>DNS Subject Alternative Names for the Certificate CR.</summary>
    public List<string>? DnsNames { get; set; }
  }

  public class IssuerRefSpec
  {
    /// <summary>Name of the cert-manager Issuer or ClusterIssuer.</summary>
    public string Name { get; set; } = "";

    /// <summary>Kind of the issuer resource: "Issuer" or "ClusterIssuer".</summary>
    public string Kind { get; set; } = "ClusterIssuer";
  }

  public class SurrealDbClusterStatus
  {
    /// <summary>SurrealDB Deployment replica counts.</summary>
    public SurrealDbReplicaStatus Surrealdb { get; set; } = new();

    /// <summary>TiKV component readiness (populated when backend is tikv).</summary>
    public TikvStatus? Tikv { get; set; }

    /// <summary>TLS certificate status (populated when spec.tls.enabled is true).</summary>
    public TlsCertificateStatus? Tls { get; set; }

    /// <summary>Auth secret status (populated when the operator auto-generates credentials).</summary>
    public AuthStatus? Auth { get; set; }

    /// <summary>Standard Kubernetes status conditions (Ready, Progressing, Degraded).</summary>
    [JsonPropertyName("conditions")]
    [JsonProperty("conditions")]
    public List<V1Condition>? Conditions { get; set; }
  }

  public class AuthStatus
  {
    /// <summary>Name of the auto-generated Secret containing root credentials.
    /// Discover with: kubectl get surrealdbcluster &lt;name&gt; -o jsonpath='{.status.auth.generatedSecretName}'</summary>
    public string? GeneratedSecretName { get; set; }
  }

  public class TlsCertificateStatus
  {
    /// <summary>True when the TLS Secret exists and contains a valid certificate.</summary>
    public bool Ready { get; set; }

    /// <summary>Certificate expiration timestamp (ISO 8601), populated by cert-manager.</summary>
    public string? NotAfter { get; set; }

    /// <summary>Scheduled renewal timestamp (ISO 8601), populated by cert-manager.</summary>
    public string? RenewalTime { get; set; }
  }

  public class SurrealDbReplicaStatus
  {
    public int Replicas { get; set; }
    public int ReadyReplicas { get; set; }
  }

  public class TikvStatus
  {
    public bool PdReady { get; set; }
    public bool TikvReady { get; set; }
    public int PdReplicas { get; set; }
    public int TikvReplicas { get; set; }

    /// <summary>Cluster ID from TiDB Operator v2 Cluster status.id.</summary>
    public string? ClusterId { get; set; }

    /// <summary>PD endpoint URL (e.g. "http://tikv-auto-tikv-pd.ns:2379") from Cluster status.pd.</summary>
    public string? PdEndpoint { get; set; }

    /// <summary>Conditions propagated from the upstream Cluster CR status (Available, Progressing, Suspended).</summary>
    [JsonPropertyName("clusterConditions")]
    [JsonProperty("clusterConditions")]
    public List<V1Condition>? ClusterConditions { get; set; }
  }

}
