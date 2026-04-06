# JuiceFS + VolSync Backup Integration Research

## Overview

Use JuiceFS as a **local S3 gateway** for VolSync Restic backups. JuiceFS runs on the k0s
cluster backed by local PVC storage, exposing an S3-compatible endpoint. VolSync pushes
backups to this endpoint — no external S3 account needed.

```
SurrealDB (RocksDB PVC) → VolSync Restic → JuiceFS S3 Gateway → Local PVC
```

## JuiceFS Architecture

JuiceFS = **metadata engine** + **object storage backend** + **POSIX/S3 interface**

| Layer | Options | Our choice for k0s |
|-------|---------|-------------------|
| Metadata | Redis, MySQL, **SQLite**, TiKV | SQLite (zero deps, single node) |
| Object storage | S3, Azure, GCS, MinIO, **local disk** | Local disk (`/var/jfs`) |
| Interface | FUSE mount, CSI driver, **S3 gateway**, Hadoop | S3 gateway |

### Why SQLite for both metadata and storage?
On a single-node k0s cluster, SQLite is the fastest path — zero external dependencies.
The S3 gateway pod mounts a PVC (or hostPath) containing both the SQLite metadata DB
and the local object data directory. The format command is simply:
```bash
juicefs format sqlite3:///data/meta.db myjfs
```
This creates a JuiceFS volume with SQLite metadata at `/data/meta.db` and object data
at the default local path `/var/jfs`. Both reside on the same node.

**Limitation**: SQLite is embedded — only one process can access it. This is fine for
a single gateway pod but won't work for multi-node production. For production, use
Redis/MySQL metadata + real S3 object storage.

## JuiceFS S3 Gateway

The gateway implements the S3 protocol on top of a JuiceFS volume. Key features:
- Supports GET, PUT, LIST, DELETE (standard S3 operations)
- Multi-bucket mode (`--multi-buckets` exports subdirectories as buckets)
- Authentication via `MINIO_ROOT_USER` / `MINIO_ROOT_PASSWORD` env vars
- Default port: 9000
- Metrics on port 9567

### Gateway startup (SQLite mode)
```bash
# Format with SQLite metadata + local disk objects
juicefs format sqlite3:///data/meta.db myjfs

# Start gateway
export MINIO_ROOT_USER=admin
export MINIO_ROOT_PASSWORD=12345678
juicefs gateway sqlite3:///data/meta.db 0.0.0.0:9000
```

### Client access
```bash
# AWS CLI
aws --endpoint-url http://juicefs-gateway:9000 s3 ls

# MinIO client
mc alias set jfs http://juicefs-gateway:9000 admin 12345678
mc ls jfs/
```

## Kubernetes Deployment

### Option 1: Helm chart (network metadata engines only)

The `juicefs-s3-gateway` Helm chart from the official `juicedata/charts` repo.
Image: `juicedata/mount:ce-v1.3.1` (latest CE release, multi-arch: amd64 ~245MB,
arm64 ~109MB, published 2025-12-03).

**WARNING**: The Helm chart's init container (format) does **not** include volume mounts.
Only the main gateway container gets volume mounts. This means `sqlite3:///data/meta.db`
fails in the init container because `/data` doesn't exist. The chart was designed for
network metadata engines (Redis, MySQL) where the format command doesn't need local disk.
**For SQLite mode, use raw manifests (Option 2) instead.**

```bash
helm repo add juicefs https://juicedata.github.io/charts/
helm upgrade --install s3-gateway juicefs/juicefs-s3-gateway \
  -n juicefs --create-namespace \
  --set image.tag=ce-v1.3.1 \
  --set secret.name=myjfs \
  --set secret.metaurl=sqlite3:///data/meta.db \
  --set secret.storage="" \
  --set secret.bucket="" \
  --set secret.accessKey=admin \
  --set secret.secretKey=12345678
```

#### Helm values.yaml reference (key fields)

```yaml
replicaCount: 1

image:
  repository: juicedata/mount
  pullPolicy: IfNotPresent
  tag: "ce-v1.3.1"           # latest CE release (chart default is ce-v1.2.3)

port: 9000
metricsPort: 9567

service:
  type: ClusterIP

resources:
  limits:
    cpu: 5000m
    memory: 5Gi
  requests:
    cpu: 1000m
    memory: 1Gi

secret:
  enabled: true
  name: ""                    # JuiceFS volume name
  metaurl: ""                 # metadata engine URL (e.g. sqlite3:///data/meta.db)
  storage: ""                 # object storage type (empty = local disk)
  accessKey: ""               # S3 gateway auth (becomes MINIO_ROOT_USER)
  secretKey: ""               # S3 gateway auth (becomes MINIO_ROOT_PASSWORD)
  bucket: ""                  # object storage bucket (empty = local)

formatOptions: ""             # extra juicefs format flags
options: ""                   # extra juicefs gateway flags
```

For our SQLite-only setup, `storage` and `bucket` are left empty — JuiceFS defaults
to local disk at `/var/jfs`. The `metaurl` is `sqlite3:///data/meta.db`.

**Note on PVC**: The Helm chart does **not** create a PVC automatically. For persistent
SQLite metadata and local object data, add `extraVolumes`/`extraVolumeMounts` pointing
to a PVC, or use a `hostPath` for k0s testing. Without persistence, data is lost on
pod restart.

### Option 2: Raw manifests (recommended for SQLite mode)

For SQLite metadata, use raw manifests so both init and main containers share volume
mounts. This is adapted from the official `deploy/juicefs-s3-gateway.yaml` with the
critical fix of adding volume mounts to the init container.

```yaml
apiVersion: v1
kind: Namespace
metadata:
  name: juicefs
---
apiVersion: apps/v1
kind: Deployment
metadata:
  name: juicefs-s3-gateway
  namespace: juicefs
spec:
  replicas: 1
  selector:
    matchLabels:
      app.kubernetes.io/name: juicefs-s3-gateway
  template:
    metadata:
      labels:
        app.kubernetes.io/name: juicefs-s3-gateway
    spec:
      initContainers:
        - name: format
          image: juicedata/mount:ce-v1.3.1
          command:
            - sh
            - -c
            - juicefs format sqlite3:///data/meta.db myjfs
          volumeMounts:                    # CRITICAL: must match main container
            - mountPath: /data
              name: juicefs-data
            - mountPath: /var/jfs
              name: juicefs-objects
      containers:
        - name: gateway
          image: juicedata/mount:ce-v1.3.1
          command:
            - sh
            - -c
            - juicefs gateway sqlite3:///data/meta.db 0.0.0.0:9000
                --metrics=0.0.0.0:9567
          env:
            - name: MINIO_ROOT_USER
              value: admin
            - name: MINIO_ROOT_PASSWORD
              value: "12345678"
          ports:
            - containerPort: 9000
              name: s3
            - containerPort: 9567
              name: metrics
          volumeMounts:
            - mountPath: /data
              name: juicefs-data
            - mountPath: /var/jfs
              name: juicefs-objects
          resources:
            requests:
              cpu: 100m
              memory: 128Mi
            limits:
              cpu: 500m
              memory: 512Mi
      volumes:
        - name: juicefs-data
          emptyDir: {}
        - name: juicefs-objects
          emptyDir: {}
---
apiVersion: v1
kind: Service
metadata:
  name: juicefs-s3-gateway
  namespace: juicefs
  labels:
    app.kubernetes.io/name: juicefs-s3-gateway
spec:
  selector:
    app.kubernetes.io/name: juicefs-s3-gateway
  ports:
    - name: s3
      port: 9000
      targetPort: 9000
    - name: metrics
      port: 9567
      targetPort: 9567
```

### Why Helm chart over JuiceFS Operator?

The JuiceFS Operator (separate from CSI driver) manages advanced features:
- **CacheGroup**: distributed cache clusters across nodes
- **WarmUp**: preload frequently-accessed data into cache
- **Sync / CronSync**: distributed data sync from external sources

These are **unnecessary for our use case** — we only need a simple S3 endpoint for
VolSync Restic backups. The Helm chart deploys exactly what we need (format init +
gateway pod + service) without the overhead of an additional operator CRD set.

### Required infrastructure on k0s (SQLite mode)
1. **JuiceFS S3 gateway Helm release** — single pod, no external deps
2. **PVC or hostPath** — for SQLite metadata (`/data/meta.db`) and objects (`/var/jfs`)
3. **No Redis needed** — SQLite is the metadata engine

## Integration with VolSync

### BackupDestination configuration
```yaml
apiVersion: surrealdb.io/v1alpha1
kind: BackupDestination
metadata:
  name: juicefs-local
spec:
  method: restic
  restic:
    repositorySecretRef:
      name: juicefs-restic-repo
---
apiVersion: v1
kind: Secret
metadata:
  name: juicefs-restic-repo
type: Opaque
stringData:
  RESTIC_REPOSITORY: s3:http://juicefs-s3-gateway.juicefs:9000/backups
  RESTIC_PASSWORD: restic-encryption-password
  AWS_ACCESS_KEY_ID: admin
  AWS_SECRET_ACCESS_KEY: 12345678
```

### VolSync ReplicationSource (created by our BackupController)
```yaml
apiVersion: volsync.backube/v1alpha1
kind: ReplicationSource
metadata:
  name: surrealdb-backup
spec:
  sourcePVC: my-cluster-data
  trigger:
    manual: "backup-20260406"
  restic:
    repository: juicefs-restic-repo
    copyMethod: Clone
```

## E2E Test Plan

### Setup steps
1. Deploy JuiceFS S3 gateway via raw manifests (see Option 2 above):
   ```bash
   kubectl apply -f deploy/juicefs-s3-gateway.yaml
   ```
2. Wait for gateway pod to be ready:
   ```bash
   kubectl -n juicefs rollout status deployment/juicefs-s3-gateway
   ```
3. Verify S3 connectivity:
   ```bash
   kubectl run s3-test --rm -it --image=amazon/aws-cli --restart=Never -- \
     --endpoint-url http://juicefs-s3-gateway.juicefs:9000 s3 ls
   ```

### Test flow
1. Create SurrealDbCluster with RocksDB backend (auto-PVC)
2. Write data via demo app
3. Create BackupDestination pointing to JuiceFS S3 gateway
4. Create Backup CR → triggers VolSync ReplicationSource
5. Verify ReplicationSource completes
6. Verify backup data exists in JuiceFS: `aws s3 ls s3://backups/`

### Cleanup
- Delete Backup, BackupDestination, SurrealDbCluster
- `kubectl delete -f deploy/juicefs-s3-gateway.yaml`
- `kubectl delete namespace juicefs`

## Key Limitations

1. **Local disk storage is single-node only** — fine for k0s testing, not for production
2. **SQLite metadata can't be shared** — Redis is required for multi-node
3. **S3 gateway is not production-grade** — for real backups, use actual S3/Azure/GCS
4. **No encryption at rest** by default — Restic encrypts data before sending
5. **Helm chart has no built-in PVC** — must add extraVolumes for persistence across restarts

## Sources

- https://juicefs.com/docs/community/guide/gateway
- https://github.com/juicedata/charts/blob/main/charts/juicefs-s3-gateway/values.yaml
- https://raw.githubusercontent.com/juicedata/juicefs/main/deploy/juicefs-s3-gateway.yaml
- https://hub.docker.com/r/juicedata/mount/tags (latest CE: `ce-v1.3.1`)
- https://juicefs.com/docs/community/reference/how_to_set_up_object_storage/
- https://volsync.readthedocs.io/en/latest/usage/restic/
