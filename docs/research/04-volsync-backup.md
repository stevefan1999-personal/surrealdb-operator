# VolSync Backup Integration Research

## Overview
VolSync provides asynchronous PVC replication and backup in Kubernetes. The Restic-based mover is specifically designed for data backup (not inter-cluster sync).

## CRD: ReplicationSource (Backup)
```yaml
apiVersion: volsync.backube/v1alpha1
kind: ReplicationSource
metadata:
  name: surrealdb-backup
spec:
  sourcePVC: surrealdb-data          # PVC to back up
  trigger:
    schedule: "0 */6 * * *"          # Cron expression (every 6 hours)
  restic:
    repository: restic-config         # Secret name with repo connection info
    pruneIntervalDays: 14             # How often to prune old snapshots
    copyMethod: Clone                 # Clone or Snapshot
    retain:
      hourly: 6
      daily: 5
      weekly: 4
      monthly: 2
      yearly: 1
    cacheCapacity: 1Gi
    cacheStorageClassName: ""         # Defaults to source PVC storage class
    cacheAccessModes:
      - ReadWriteOnce
```

## CRD: ReplicationDestination (Restore)
Used for restoring from a Restic backup repository into a new PVC.

## Repository Secret
```yaml
apiVersion: v1
kind: Secret
metadata:
  name: restic-config
type: Opaque
stringData:
  RESTIC_REPOSITORY: s3:https://s3.example.com/bucket/path
  RESTIC_PASSWORD: restic-password
  AWS_ACCESS_KEY_ID: access-key
  AWS_SECRET_ACCESS_KEY: secret-key
```

## Integration Strategy for Our Operator
1. Operator creates `ReplicationSource` CR when user specifies backup policy on SurrealDbCluster
2. Operator manages the `restic-config` Secret with user-provided S3/storage credentials
3. Schedule is configurable per-cluster via `BackupPolicy` CRD or inline in SurrealDbCluster spec
4. Retention policy configurable (hourly/daily/weekly/monthly/yearly)
5. Operator monitors ReplicationSource status for backup health

## Key Considerations
- VolSync must be pre-installed in the cluster (separate Helm install)
- Each PVC needs unique repository path within the backup backend
- `copyMethod: Clone` requires CSI volume cloning support; `Snapshot` requires CSI snapshots
- The `unlock` field can clear stale Restic locks

## Sources
- https://volsync.readthedocs.io/en/latest/usage/restic/
- https://github.com/backube/volsync
