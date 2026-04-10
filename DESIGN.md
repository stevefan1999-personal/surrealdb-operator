# Design

## CRD Design

### SurrealDbCluster (Primary CR)

The root custom resource representing a complete SurrealDB deployment.

```yaml
apiVersion: surrealdb.io/v1alpha1
kind: SurrealDbCluster
metadata:
  name: my-cluster
  namespace: surrealdb
spec:
  # SurrealDB configuration
  surrealdb:
    replicas: 3
    image:
      repository: surrealdb/surrealdb
      tag: v3.0.5
      pullPolicy: IfNotPresent
    port: 8000
    logLevel: info
    auth:
      rootUsername: root
      rootPasswordSecretRef:
        name: surrealdb-root-password
        key: password
    resources:
      requests:
        cpu: 500m
        memory: 512Mi
      limits:
        cpu: "2"
        memory: 2Gi

  # Storage backend
  storage:
    backend: tikv  # tikv | memory | rocksdb
    tikv:
      pdReplicas: 3
      tikvReplicas: 3
      pdStorage:
        storageClassName: standard
        size: 1Gi
      tikvStorage:
        storageClassName: standard
        size: 10Gi
    persistence:  # For rocksdb backend
      enabled: false
      storageClassName: standard
      size: 10Gi
      accessModes:
        - ReadWriteOnce

  # Networking
  service:
    type: ClusterIP
    port: 8000
  ingress:
    enabled: false
    className: ""
    hosts: []
    tls: []

  # Scheduling
  nodeSelector: {}
  tolerations: []
  affinity: {}
  podAnnotations: {}
  podSecurityContext: {}
  securityContext: {}

  # Advanced
  extraEnv: []
  extraVolumes: []
  extraVolumeMounts: []
  initContainers: []
  extraContainers: []
  serviceAccount:
    create: true
    name: ""
  updateStrategy:
    type: RollingUpdate

status:
  surrealdb:
    readyReplicas: 3
    replicas: 3
  tikv:
    pdReady: true
    tikvReady: true
    pdReplicas: 3
    tikvReplicas: 3
    clusterId: "7625479346897390189"
    pdEndpoint: "http://my-cluster-tikv-pd.ns:2379"
    clusterConditions:
      - type: Available
        status: "True"
      - type: Progressing
        status: "False"
  auth:
    generatedSecretName: my-cluster-auth
  conditions:
    - type: Ready
      status: "True"
      reason: AllReplicasReady
      message: All SurrealDB replicas are ready
    - type: Progressing
      status: "False"
      reason: NewReplicaSetAvailable
    - type: Degraded
      status: "False"
      reason: AllReplicasReady
    - type: SurrealDBHealthy
      status: "True"
      reason: HealthCheckPassed
      message: SurrealDB /health endpoint returned 200
    - type: TiKVReady
      status: "True"
      reason: TiKVReady
      message: TiKV cluster is healthy and ready
```

## Controller Design

### SurrealDbClusterController
Primary reconciler. Orchestrates all sub-resources:
1. **TiKV reconciliation**: Creates/updates `Cluster`, `PDGroup`, and `TiKVGroup` CRs (TiDB Operator v2, `core.pingcap.com/v1alpha1`) if `storage.backend == tikv`
2. **SurrealDB reconciliation**: Creates Deployment, Service, ServiceAccount
3. **Ingress reconciliation**: Creates Ingress if enabled
4. **Backup reconciliation**: Creates VolSync `ReplicationSource` if backup enabled
5. **Status aggregation**: Reads status from all managed resources, updates cluster status

### Reconciliation Strategy
- **Requeue interval**: 5 minutes for healthy clusters
- **Error requeue**: 30 seconds on transient failures
- **Status conditions**: Follow Kubernetes conventions (Ready, Progressing, Degraded)

### Owner References
All managed resources carry owner references back to the SurrealDbCluster CR:
- Ensures cascading delete when cluster is removed
- Prevents orphaned resources

## Networking Design

### Service

The operator always creates a `Service` in the same namespace as the `SurrealDbCluster`.
The Service carries an owner reference so it is garbage-collected when the cluster is deleted.

| `spec.service.type` | When to use |
|---------------------|-------------|
| `ClusterIP` (default) | Internal-only access; expose via Ingress or port-forward |
| `NodePort` | Dev/test environments without a load-balancer controller |
| `LoadBalancer` | Cloud clusters with a cloud load-balancer provider |

The Service is **idempotent on create only** — the controller does not update an existing Service
to avoid clobbering cloud-assigned node ports or load-balancer IPs.

### Ingress

When `spec.ingress.enabled: true`, the operator creates a `networking.k8s.io/v1 Ingress`
resource backed by the cluster's Service. Key fields:

- `spec.ingress.className` — maps to `spec.ingressClassName` (e.g. `nginx`, `traefik`)
- `spec.ingress.hosts[*].host` — virtual host name(s)
- `spec.ingress.hosts[*].paths` — path prefix rules (default: `/ Prefix`)
- `spec.ingress.tls` — standard `networking.k8s.io/v1` TLS entries

The Ingress is **updated on every reconcile** to reflect spec changes (host rules, TLS).
Owner reference ensures it is removed when the cluster is deleted.

### Example: full networking configuration

```yaml
service:
  type: ClusterIP
  port: 8000

ingress:
  enabled: true
  className: nginx
  hosts:
    - host: surrealdb.example.com
      paths:
        - path: /
          pathType: Prefix
  tls:
    - secretName: surrealdb-tls
      hosts:
        - surrealdb.example.com
```

### Future: Gateway API

Gateway API (`gateway.networking.k8s.io`) support is planned for a future release.
It would replace Ingress with `HTTPRoute` resources bound to a shared `Gateway`,
enabling more expressive traffic policies (header matching, weight-based routing) without
requiring an Ingress controller.

## Scaling Design

### Manual Scaling
- Update `spec.surrealdb.replicas` → controller updates Deployment replicas
- Update `spec.storage.tikv.tikvReplicas` → controller updates TidbCluster spec

### Auto-Scaling (future)
- HPA on SurrealDB Deployment based on CPU/memory
- TiKV auto-scaling via TiDB Operator's built-in autoscaler

## Backup Design

### Three-CRD Backup System

Backups are managed by three independent namespaced CRDs:

| CRD | Controller | Purpose |
|-----|------------|---------|
| `BackupDestination` | `BackupDestinationController` | Repository config (Restic or Rclone); validates secret existence |
| `Backup` | `BackupController` | Single backup instance with full lifecycle state machine |
| `BackupSchedule` | `BackupScheduleController` | Cron trigger with GFS retention and hard-limit GC |

See [docs/design/01-backup-system.md](docs/design/01-backup-system.md) for full schema and lifecycle documentation.

### Backup Lifecycle (Backup CR)

```
No conditions        → Initial state (equivalent to "Waiting")
Synchronizing=True   → VolSync ReplicationSource created and syncing
Complete=True        → Backup data stored in repository
Failed=True          → Terminal failure (kept for audit)
Expired=True         → Retention policy expired this backup
DataVerified=True    → Backup data confirmed present in repository
DataVerified=False   → ReplicationSource missing, data may be lost
```

The `BackupController` uses a conditions-based model (not a phase enum), requeueing at 30s
during active operations and 5 min during steady state.

### Freeze Strategy per Backend

| Backend | Consistency method |
|---------|--------------------|
| RocksDb | Scale Deployment to 0 replicas → snapshot PVC → restore replicas |
| TiKV | One VolSync `ReplicationSource` per TiKV PVC (best-effort cross-PVC) |
| Memory | Immediately fails — no PVCs to back up |

### GFS Retention (BackupSchedule)

`BackupScheduleController` runs a Grandfather-Father-Son algorithm on each reconcile:
- Computes a _keep set_ from `retain.last/hourly/daily/weekly/monthly/yearly` windows
- Marks `Active` backups outside all windows as `Expired` (soft delete)
- Deletes `NonExistent` Backup CRs (stale references)
- Enforces `hardRetentionLimit`: deletes oldest `Expired` (then `Active`) CRs until within limit

## Auto-Generated Auth

When `spec.surrealdb.auth` is absent **or** `spec.surrealdb.auth.rootPasswordSecretRef` is not set,
the operator automatically provisions a root-credential Secret — inspired by the
[CloudNativePG (CNPG)](https://cloudnative-pg.io/) pattern for cluster-managed credentials.

### Behaviour

1. On every reconcile, the controller checks whether a user-supplied `rootPasswordSecretRef` is
   configured.
2. If not, it looks for an existing Secret named `{clusterName}-auth` in the same namespace.
3. If the Secret is absent, a 32-character cryptographically random alphanumeric password is
   generated with `RandomNumberGenerator` and stored in a new Secret:
   - **Keys**: `username` (`root`) and `password` (generated value)
   - **Labels**: standard operator labels plus `app.kubernetes.io/component: auth`
   - **Owner reference**: `controller=true` so the Secret is garbage-collected on cluster deletion
4. The generated Secret is wired into the in-memory spec as `rootPasswordSecretRef` so all
   downstream reconcilers (env vars, `surreal start` args) consume it transparently.
5. The idempotency contract: once the Secret exists it is **reused** on all subsequent reconciles —
   the password is never rotated automatically.

### Status field

The auto-generated Secret name is recorded in `status.auth.generatedSecretName` so users can
discover it without inspecting the operator logs:

```bash
kubectl get surrealdbcluster my-cluster \
  -o jsonpath='{.status.auth.generatedSecretName}'
# → my-cluster-auth

kubectl get secret my-cluster-auth \
  -o jsonpath='{.data.password}' | base64 -d
# → <generated password>
```

### When to supply your own credentials

Set `spec.surrealdb.auth.rootPasswordSecretRef` to reference an existing Secret and the
auto-generation path is skipped entirely. The `status.auth` field will be absent in that case.

## TLS Design

When `spec.tls.enabled: true`, the operator enables HTTPS on the SurrealDB HTTP/WebSocket port
by injecting `--web-crt` and `--web-key` flags and mounting a TLS Secret as a volume.

### Two TLS Modes

#### Mode 1: cert-manager-managed Certificate (recommended)

When `spec.tls.issuerRef` is set, the operator creates a cert-manager `Certificate` CR:

```yaml
tls:
  enabled: true
  issuerRef:
    name: letsencrypt-prod
    kind: ClusterIssuer
  dnsNames:
    - surrealdb.example.com
  secretName: surrealdb-tls-secret   # optional; defaults to <cluster-name>-tls
```

cert-manager provisions the Secret automatically and renews the certificate before expiry.
The operator mounts the Secret into the SurrealDB pod and passes `--web-crt`/`--web-key` to
`surreal start`.

#### Mode 2: BYO Secret

When `spec.tls.issuerRef` is absent but `spec.tls.secretName` is set, the operator assumes the
Secret is pre-existing (user-managed or from an external certificate source) and mounts it
directly without creating a `Certificate` CR.

```yaml
tls:
  enabled: true
  secretName: my-existing-tls-secret
```

### Reconciliation Steps (TLS path)

The TLS reconciliation is inserted between Ingress and Status in the reconcile loop:

1. If `spec.tls.enabled && spec.tls.issuerRef != null` → create/update `Certificate` CR
2. Check TLS Secret exists and contains `tls.crt` / `tls.key`
3. Inject TLS volume + volumeMount into Deployment spec
4. Add `--web-crt=/tls/tls.crt --web-key=/tls/tls.key` to container args
5. Update `status.tls` from `Certificate.status`

### Ingress + cert-manager

When both `spec.ingress.enabled: true` and `spec.tls.enabled: true`, the operator annotates
the Ingress with `cert-manager.io/cluster-issuer` (or `cert-manager.io/issuer` for namespaced
issuers). This triggers cert-manager's Ingress shim, which auto-creates the `Certificate` CR
without the operator needing to do so explicitly.

### Status

```yaml
status:
  tls:
    ready: true
    notAfter: "2026-07-04T06:00:00Z"
    renewalTime: "2026-06-19T06:00:00Z"
```

## Admission Webhook Design

KubeOps.Operator.Web registers `ValidationWebhook<T>` subclasses as ASP.NET Core
controllers. The operator host must use `WebApplication` (not the generic `IHost`)
so that HTTP routing is available for the Kubernetes API server to call.

### CRD Presence Probe

All four webhooks share the same "is this CRD installed?" pattern:

```csharp
try {
  await client.GetAsync<T>("__probe__", ns, ct);
  return true;  // null = object not found, but API group is registered
} catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound) {
  return false; // 404 = API group absent → CRD not installed
}
```

KubeOps client returns `null` for a missing object but throws `HttpOperationException(404)`
when the API group itself is not registered, which distinguishes "CRD installed, object absent"
from "CRD not installed".

### Webhooks

| Webhook | Trigger | Checks |
|---------|---------|--------|
| `SurrealDbClusterValidationWebhook` | Create, Update | TiKV backend → TiDB Operator v2 `Cluster` CRD present (`core.pingcap.com/v1alpha1`); TLS with `issuerRef` → cert-manager CRD present |
| `BackupValidationWebhook` | Create | VolSync `ReplicationSource` CRD present; `BackupDestination` exists and `.status.ready`; cluster exists; backend ≠ Memory |
| `BackupScheduleValidationWebhook` | Create | VolSync CRD present; `BackupDestination` exists and ready; cluster exists |
| `BackupDestinationValidationWebhook` | Create, Update | Restic: `repositorySecretRef` secret exists, optional `passwordSecretRef` exists; Rclone: `rcloneConfigSecretRef` secret exists, `destinationPath` non-empty |

### Host Registration

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddKubernetesOperator().RegisterComponents();
builder.Services.AddControllers();
var app = builder.Build();
app.UseRouting();
app.MapControllers();
await app.RunAsync();
```

`RegisterComponents()` (KubeOps source generator output) registers all controllers,
finalizers, and webhooks discovered in the assembly.

## Testing Strategy

Test framework: **TUnit 1.0.0** with NSubstitute for mocking.

### Unit Tests (`SurrealDb.Operator.Tests/`, `SurrealDb.Operator.Crd.Tests/`)
- Controller reconciliation logic with mocked Kubernetes client (`NSubstitute`)
- CRD default value and validation tests
- `TikvReconciler` and `BackupReconciler` unit tests with mocked client
- Status computation and condition-building tests
- Admission webhook allow/deny paths (`WebhookValidationTests.cs`): 28 tests covering
  all four webhooks — CRD probe simulation via `HttpOperationException(404)`, secret
  existence checks, and backend-specific rejection paths

### Integration Tests (`SurrealDb.Operator.Tests/Integration/`)
Run via `dotnet run --project` (not `dotnet test`) due to Microsoft.Testing.Platform on .NET 10:

| Class | Backend | What is verified |
|-------|---------|-----------------|
| `SurrealDbClusterIntegrationTests` | memory | Deployment, Service, SA, ConfigMap creation; scale; cascade delete |
| `RocksDbBackendTests` | rocksdb | Volume mount at `/data`, PVC reference, container args, status phase |
| `TikvBackendTests` | tikv | TikvCluster/PDGroup/TiKVGroup CR creation, owner reference, spec, gate, cascade delete |

Integration tests require `KUBECONFIG` to point at a live k0s cluster. RocksDB tests auto-skip
when no default StorageClass is present. TiKV tests require TiDB Operator v2 installed
(`kubectl apply -f bundle.yaml` from the `core.pingcap.com` releases).

### E2E Tests (`SurrealDb.Operator.Tests/Integration/`)
- `BackupE2ETests`: full lifecycle tests against real VolSync + JuiceFS S3 gateway — exercises Backup CR creation, ReplicationSource provisioning, condition transitions (Synchronizing → Complete), and DataVerified verification
- Backup condition assertion helpers: `HasCondition(entity, type, status)` pattern used across all backup tests

## Implementation Notes

### Default image tag
Default SurrealDB image: `surrealdb/surrealdb:v3.0.5` (updated from `latest` to pin a stable release).

### PVC lifecycle for RocksDB backend
When `storage.backend: rocksdb` and `persistence.enabled: true`, the operator **auto-creates** a
PVC named `{cluster-name}-data` with the size and storageClassName from `persistence`. The PVC
carries an owner reference and is cascade-deleted with the cluster.

Alternatively, users can bring their own PVC by setting `persistence.existingClaimName`. When set,
the operator skips PVC creation and mounts the specified claim directly. This is useful for
pre-provisioned volumes or advanced storage configurations.

**Update strategy**: RocksDB uses a single-writer LOCK file, so the operator should use `Recreate`
strategy (not `RollingUpdate`) to prevent two pods competing for the lock during upgrades.

### TiKV gate
When `storage.backend: tikv`, the controller returns early with a 30-second requeue if either the
`PDGroup` or `TiKVGroup` is not yet ready. The SurrealDB Deployment is only created once both
components report ready, preventing crash-loop restarts during initial provisioning.

The operator creates three TiDB Operator v2 CRs per cluster:

| CR | Name pattern | API |
|----|-------------|-----|
| `Cluster` | `{name}-tikv` | `core.pingcap.com/v1alpha1` |
| `PDGroup` | `{name}-pd` | `core.pingcap.com/v1alpha1` |
| `TiKVGroup` | `{name}-tikv` | `core.pingcap.com/v1alpha1` |

