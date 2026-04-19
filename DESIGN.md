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
4. **Status aggregation**: Reads status from all managed resources, updates cluster status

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

## Backup Design (Velero-based)

### Four-CRD Backup System

Backups are managed by four independent namespaced CRDs. Our controllers translate user
intent into Velero CRs in the `velero` namespace and mirror Velero status back as
conditions on our CRs. Velero owns snapshot orchestration, file-system backup (Kopia),
storage location management, and TTL cleanup.

| CRD | Controller | Purpose |
|-----|------------|---------|
| `BackupDestination` | `BackupDestinationController` | S3-compatible repository config; provisions a Velero `BackupStorageLocation` (BSL) cross-namespace |
| `Backup` | `BackupController` | Single backup instance; creates a Velero `Backup` CR scoped to the cluster's namespace + label selector |
| `BackupSchedule` | `BackupScheduleController` | Cron trigger; creates a Velero `Schedule` and mirrors spawned Backups back as `surrealdb.io/Backup` CRs (so our GFS retention/GC pipeline still applies) |
| `Restore` (NEW) | `RestoreController` | Recreates resources + data from a previous Backup; creates a Velero `Restore` CR |

### BackupDestination Spec (Velero BSL wrapper)

```yaml
apiVersion: surrealdb.io/v1alpha1
kind: BackupDestination
metadata:
  name: juicefs-local
spec:
  provider: aws                # any S3-compatible plugin
  bucket: myjfs
  prefix: surrealdb            # optional sub-path inside the bucket
  config:                      # passed verbatim to BSL spec.config
    region: minio
    s3ForcePathStyle: "true"
    s3Url: http://juicefs-s3-gateway.juicefs:9000
  credentialSecretRef:
    name: juicefs-velero-creds # Secret with [default] AWS-style creds
    key: cloud
  backupSyncPeriod: 1m
status:
  bslName: default-juicefs-local
  phase: Available             # passthrough of Velero BSL phase
  ready: true
  conditions:
    - type: Ready
      status: "True"
      reason: BslAvailable
```

Drops the legacy `method`/`restic`/`rclone` fields. The operator copies the credential
Secret cross-namespace (under the same key) and provisions a BSL named
`{ns}-{name}-bsl` in the velero namespace via SSA-patch (works around the typed
serializer dropping `spec.config` — a known KubernetesClient bug).

### Restore Spec (NEW)

```yaml
apiVersion: surrealdb.io/v1alpha1
kind: Restore
metadata:
  name: rocksdb-juicefs-restore-1
spec:
  backupRef:
    name: rocksdb-juicefs-backup-1     # surrealdb.io/Backup to restore from
  targetClusterRef: {}                 # optional: restore into a different cluster
  namespaceMapping:                    # optional: rename namespaces on restore
    default: recovered
  restorePVs: true                     # restore PVCs + PVs
status:
  veleroRestoreName: default-rst-1-rst
  veleroPhase: Completed
  startedAt: ...
  completedAt: ...
  conditions:
    - type: Restoring
      status: "False"
    - type: Complete
      status: "True"
```

### Backup Lifecycle (conditions-based)

The `BackupController` uses a conditions-based model. Velero phase is passthrough on
`status.veleroPhase`; we map it to user-facing conditions:

| Velero Backup phase | Our condition |
|---|---|
| `New`, `Queued`, `InProgress`, `WaitingForPluginOperations` | `Synchronizing=True` |
| `Completed` | `Complete=True`, `Synchronizing=False` |
| `Failed`, `PartiallyFailed`, `FailedValidation` | `Failed=True` |
| (our retention pass) | `Expired=True` |
| (periodic check that Velero Backup CR still exists) | `DataVerified=True/False` |

Same condition vocabulary applies to `Restore` with `Restoring`/`Complete`/`Failed`.

### Backend behaviour

| Backend | Consistency method |
|---------|--------------------|
| RocksDb | Velero+Kopia FSB on the running pod's mounted PVC; RocksDB WAL replay handles the small inconsistency window on restore |
| TiKV    | Single Velero Backup with `orLabelSelectors` covering all TiKV pods (cross-PVC consistency) |
| Memory  | Immediately fails — no PVCs to back up |

**Why no scale-to-0 freeze**: Velero's File-System Backup (Kopia) only creates
`PodVolumeBackup` CRs for volumes mounted in a RUNNING pod. Scaling the Deployment to 0
unmounts the PVC and Velero silently skips the volume backup, leaving us with manifest
backup only. For stricter consistency users may add Velero exec pre/post hooks via pod
annotations on the SurrealDB Deployment template (future work).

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
| `BackupValidationWebhook` | Create | Velero `Backup` CRD present; `BackupDestination` exists and `.status.ready`; cluster exists; backend ≠ Memory |
| `BackupScheduleValidationWebhook` | Create | Velero CRD present; `BackupDestination` exists and ready; cluster exists |
| `BackupDestinationValidationWebhook` | Create, Update | `credentialSecretRef` secret exists; `bucket` non-empty; `config.s3Url` non-empty |
| `RestoreValidationWebhook` | Create | Source `Backup` CR exists and has `Complete=True` condition |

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
- `BackupE2ETests`: full lifecycle tests against real Velero + JuiceFS S3 gateway — exercises Backup CR creation, VeleroBackup provisioning, condition transitions (Synchronizing → Complete), DataVerified verification, and Restore CR roundtrip (data drop + recovery)
- Requires: Velero + node-agent installed (`just velero-install`), JuiceFS S3 gateway running, csi-driver-host-path installed, SurrealDB pod running as root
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

