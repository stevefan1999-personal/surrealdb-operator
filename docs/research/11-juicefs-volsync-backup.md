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
| Metadata | Redis, MySQL, SQLite, TiKV | Redis (single pod) |
| Object storage | S3, Azure, GCS, MinIO, **local disk** | Local disk (`/var/jfs`) |
| Interface | FUSE mount, CSI driver, **S3 gateway**, Hadoop | S3 gateway |

### Why Redis not SQLite for metadata?
SQLite is embedded — only the host can access it. Since the S3 gateway pod needs to
access the same metadata as any CSI-provisioned volumes, Redis is required even on a
single-node cluster.

## JuiceFS S3 Gateway

The gateway implements the S3 protocol on top of a JuiceFS volume. Key features:
- Supports GET, PUT, LIST, DELETE (standard S3 operations)
- Multi-bucket mode (`--multi-buckets` exports subdirectories as buckets)
- Authentication via `MINIO_ROOT_USER` / `MINIO_ROOT_PASSWORD` env vars
- Default port: 9000
- Metrics on port 9567

### Gateway startup
```bash
export MINIO_ROOT_USER=admin
export MINIO_ROOT_PASSWORD=12345678
juicefs gateway redis://localhost:6379/1 0.0.0.0:9000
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

### Option 1: Helm chart (recommended)
```bash
helm repo add juicefs https://juicedata.github.io/charts/
helm upgrade --install s3-gateway juicefs/juicefs-s3-gateway \
  -n juicefs --create-namespace \
  -f values.yaml
```

### Option 2: Raw manifests
The official deployment (`deploy/juicefs-s3-gateway.yaml`) consists of:
- **Init container**: runs `juicefs format` to initialize the volume
- **Main container**: runs `juicefs gateway ${METAURL} ${NODE_IP}:9000`
- **Service**: exposes ports 9000 (S3 API) and 9567 (metrics)
- **Secret**: `juicefs-secret` with METAURL, access key, secret key

### Required infrastructure on k0s
1. **Redis**: single pod for metadata
2. **JuiceFS S3 gateway**: deployment + service
3. **Local storage**: JuiceFS stores data at `/var/jfs` (default for root) on the node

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
  RESTIC_REPOSITORY: s3:http://juicefs-gateway.juicefs:9000/backups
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
1. Deploy Redis: `helm install redis oci://registry-1.docker.io/bitnamicharts/redis -n juicefs --create-namespace --set auth.enabled=false --set architecture=standalone`
2. Create JuiceFS secret with Redis URL + local storage config
3. Deploy JuiceFS S3 gateway
4. Verify S3 access: `aws --endpoint-url http://juicefs-gateway:9000 s3 ls`

### Test flow
1. Create SurrealDbCluster with RocksDB backend (auto-PVC)
2. Write data via demo app
3. Create BackupDestination pointing to JuiceFS S3 gateway
4. Create Backup CR → triggers VolSync ReplicationSource
5. Verify ReplicationSource completes
6. Verify backup data exists in JuiceFS: `aws s3 ls s3://backups/`

### Cleanup
- Delete Backup, BackupDestination, SurrealDbCluster
- Uninstall JuiceFS gateway + Redis

## JuiceFS Operator (Advanced)

The JuiceFS Operator (separate from CSI driver) manages:
- **CacheGroup**: distributed cache clusters across nodes
- **WarmUp**: preload frequently-accessed data into cache
- **Sync / CronSync**: distributed data sync from external sources

For our E2E test, the **S3 gateway alone** is sufficient. The operator would add
value for multi-node production deployments with cache coordination.

## Key Limitations

1. **Local disk storage is single-node only** — fine for k0s testing, not for production
2. **SQLite metadata can't be shared** — Redis is required
3. **S3 gateway is not production-grade** — for real backups, use actual S3/Azure/GCS
4. **No encryption at rest** by default — Restic encrypts data before sending

## Sources

- https://juicefs.com/docs/community/guide/gateway
- https://juicefs.com/docs/csi/guide/juicefs-operator/
- https://juicefs.com/docs/community/reference/how_to_set_up_object_storage/
- https://github.com/juicedata/juicefs/blob/main/deploy/juicefs-s3-gateway.yaml
- https://volsync.readthedocs.io/en/latest/usage/restic/
