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
      tag: latest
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

### Unit Tests
- Controller reconciliation logic with mocked Kubernetes client
- CRD validation and default value tests
- Status computation tests

### Integration Tests
- Deploy to local k0s cluster (`k0s kubectl`)
- Create SurrealDbCluster CR and verify all resources created
- Test scaling operations
- Test backup creation
- Test deletion and cleanup
