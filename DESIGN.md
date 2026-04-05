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

  # Backup (VolSync integration)
  backup:
    enabled: false
    schedule: "0 */6 * * *"
    repositorySecretRef:
      name: restic-config
    retain:
      hourly: 6
      daily: 5
      weekly: 4
      monthly: 2
      yearly: 1
    pruneIntervalDays: 14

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
  phase: Running  # Pending | Provisioning | Running | Scaling | Upgrading | Failed
  surrealdb:
    readyReplicas: 3
    replicas: 3
  tikv:
    pdReady: true
    tikvReady: true
    pdReplicas: 3
    tikvReplicas: 3
  backup:
    lastBackupTime: "2026-04-05T12:00:00Z"
    lastBackupStatus: Succeeded
  conditions:
    - type: Ready
      status: "True"
      reason: AllComponentsReady
    - type: TiKVReady
      status: "True"
    - type: BackupHealthy
      status: "True"
```

## Controller Design

### SurrealDbClusterController
Primary reconciler. Orchestrates all sub-resources:
1. **TiKV reconciliation**: Creates/updates `TidbCluster` CR if `storage.backend == tikv`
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

### VolSync Integration
When `spec.backup.enabled: true`:
1. Operator creates a `restic-config` Secret (or references user-provided one)
2. Operator creates VolSync `ReplicationSource` pointing to TiKV PVCs
3. Schedule defined by `spec.backup.schedule` (cron format)
4. Retention policy from `spec.backup.retain`

### Backup Scope
For TiKV-backed clusters, backups target the TiKV PVCs (data lives in TiKV, not SurrealDB).
For file-backed clusters, backups target the SurrealDB data PVC.

## Testing Strategy

Test framework: **TUnit 1.0.0** with NSubstitute for mocking.

### Unit Tests (`SurrealDb.Operator.Tests/`, `SurrealDb.Operator.Crd.Tests/`)
- Controller reconciliation logic with mocked Kubernetes client (`NSubstitute`)
- CRD default value and validation tests
- `TikvReconciler` and `BackupReconciler` unit tests with mocked client
- Status computation and condition-building tests

### Integration Tests (`SurrealDb.Operator.Tests/Integration/`)
Run via `dotnet run --project` (not `dotnet test`) due to Microsoft.Testing.Platform on .NET 10:

| Class | Backend | What is verified |
|-------|---------|-----------------|
| `SurrealDbClusterIntegrationTests` | memory | Deployment, Service, SA, ConfigMap creation; scale; cascade delete |
| `RocksDbBackendTests` | rocksdb | Volume mount at `/data`, PVC reference, container args, status phase |
| `TikvBackendTests` | tikv | TidbCluster CR creation, owner reference, spec, gate, cascade delete |

Integration tests require `KUBECONFIG` to point at a live k0s cluster. RocksDB tests auto-skip
when no default StorageClass is present. TiKV tests require TiDB Operator installed in
`tidb-admin` namespace.

## Implementation Notes

### Default image tag
Default SurrealDB image: `surrealdb/surrealdb:v3.0.5` (updated from `latest` to pin a stable release).

### PVC lifecycle for RocksDB backend
The operator creates a Deployment that **references** a PVC named `{cluster-name}-data` by volume
mount but does **not** create the PVC itself. The user must provision the PVC before deploying with
`storage.backend: rocksdb` and `persistence.enabled: true`, or rely on a storage provisioner.

### TiKV gate
When `storage.backend: tikv`, the controller returns early with a 30-second requeue if the
`TidbCluster` is not yet ready. The SurrealDB Deployment is only created once TiKV reports ready,
preventing crash-loop restarts during initial provisioning.

### BackupReconciler status
`BackupReconciler` is implemented as a static helper class but is not yet called from the
controller's reconcile loop. VolSync `ReplicationSource` creation is scaffolded for a future
release.
