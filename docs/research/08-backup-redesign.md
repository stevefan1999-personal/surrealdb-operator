# Backup System Redesign Research

> **Status (2026-04)**: The 3-CRD shape proposed here (`BackupDestination` /
> `Backup` / `BackupSchedule`) was adopted and remains the production model.
> The VolSync/Restic implementation details below were superseded by the Velero
> migration; see [13-velero-migration-plan.md](13-velero-migration-plan.md) for
> the executed migration and [12-velero-architecture.md](12-velero-architecture.md)
> for the current backup-engine reference.

## Motivation

The original backup design embedded `spec.backup` directly in `SurrealDbCluster`. This couples
backup configuration to cluster lifecycle, prevents reuse of backup destinations across clusters,
and offers no lifecycle model (no phases, no GC, no expiry). The redesign separates concerns into
three independent CRDs that compose cleanly.

---

## 1. Consistency Strategies by Storage Backend

### RocksDB

SurrealDB uses RocksDB as an embedded engine. RocksDB supports atomic checkpoints via its native
checkpoint API, which captures a point-in-time consistent snapshot without pausing writes for long.

**Strategy:** Before triggering a VolSync backup, the operator issues a quiesce or checkpoint
request to the SurrealDB HTTP API (if such an endpoint exists), or pauses writes by scaling
replicas to zero briefly. The preferred approach is:

1. Call `DEFINE TRANSACTION` / `COMMIT` via SurrealDB API to flush WAL
2. Trigger a RocksDB checkpoint (SurrealDB surfaces this via an admin API or startup flag)
3. Signal VolSync `ReplicationSource` to start an immediate sync via `trigger.manual: true`
4. Resume writes

Because VolSync's Restic mover uses `copyMethod: Clone` (CSI volume clone) or
`copyMethod: Snapshot` (CSI VolumeSnapshot), the PVC is snapped atomically at the storage layer.
If the CSI driver supports snapshots, `Snapshot` copyMethod is preferred — the storage system
takes a crash-consistent snapshot without needing application quiesce.

**Backup target:** Single PVC `{cluster-name}-data`

### TiKV

TiKV is a distributed transactional key-value store. Each TiKV pod has its own RocksDB storage
PVC. Point-in-time consistency across multiple TiKV nodes requires coordinated snapshots.

**Strategy options:**

1. **TiDB Operator Backup CR** (`pingcap.com/v1alpha1/Backup`): The TiDB Operator ships its own
   backup subsystem that integrates with BR (Backup & Restore) tool. The operator's `Backup` CR
   triggers a consistent cluster-wide snapshot. This is the preferred path when TiDB Operator is
   available.

2. **CSI VolumeSnapshot per TiKV PVC:** If TiDB Operator backup is unavailable, the operator can
   trigger CSI snapshots of each `storage-{cluster}-tikv-{i}` PVC simultaneously. This achieves
   storage-level consistency per PVC but does not guarantee cross-PVC transactional consistency.
   Acceptable for disaster recovery scenarios where some data loss is tolerable.

3. **VolSync per PVC (current approach):** Creates one `ReplicationSource` per TiKV PVC. No
   cross-PVC ordering guarantee. Weakest consistency — suitable only for best-effort backups.

**Preferred:** TiDB Operator Backup CR when available; fall back to CSI snapshots.

**Backup targets:** `storage-{tidb-cluster-name}-tikv-{0..N}` PVCs (one per replica)

### Memory

No persistent storage. Backup is undefined and must be skipped. The operator sets
`status.phase = NonExistent` immediately when `spec.clusterRef` points to a memory-backed cluster.

---

## 2. VolSync: Restic vs Rclone

| Dimension | Restic | Rclone |
|---|---|---|
| **Primary use** | Backup with deduplication | Multi-cloud sync / mirror |
| **Deduplication** | Content-addressed chunking — only changed blocks transferred | None — syncs full files |
| **Encryption** | Built-in AES-256 (repository password) | Optional (rclone crypt) |
| **Versioning** | Native snapshot model with retention policies | No snapshots; mirrors current state |
| **Restore granularity** | Any past snapshot by ID or timestamp | Only current state |
| **Backend support** | S3, GCS, Azure, SFTP, B2, REST server | 40+ backends (same plus SMB, WebDAV, etc.) |
| **Prune / GC** | `forget --prune` with keep-last/hourly/daily/weekly/monthly/yearly | N/A |
| **VolSync mover** | `ReplicationSource.spec.restic` | `ReplicationSource.spec.rclone` |
| **VolSync Rclone notes** | — | Requires rclone config file in Secret; no retention |

**Decision:** Use **Restic** as the default backup method. It provides deduplication, encryption,
and snapshot-based retention — all essential for database backups where data changes incrementally.
Rclone is available as an alternative for users who need a specific backend Restic does not support
or who want to mirror to an existing rclone-compatible store.

The `BackupDestination` CRD encodes this choice in `spec.method: restic | rclone`.

---

## 3. Backup Lifecycle Patterns (Reference Implementations)

### Velero

Velero separates `BackupStorageLocation` (destination config) from `Backup` (individual backup
instance) and `Schedule` (cron trigger). A `Backup` object is immutable after creation and
transitions through phases: `New → InProgress → Completed | Failed | PartiallyFailed`. Expired
backups move to `Deleting`. GC is handled by a controller that watches `Backup` objects with
`status.expiration < now`.

**Adopted patterns:**
- Separate destination, instance, and schedule CRDs
- Immutable phase progression
- `expiresAt` field on each backup instance
- GC controller deletes expired instances

### Longhorn

Longhorn uses `BackupVolume` (per-volume repository metadata) and `Backup` (per-snapshot record).
Backups are immutable records. Recurring jobs use `RecurringJob` with `retain` count.
`RecurringJob` creates `Snapshot` and then `Backup` objects. GC removes backups beyond the retain
count.

**Adopted patterns:**
- `retain.last` as a hard count limit per schedule
- Hourly/daily/weekly/monthly/yearly retention buckets (Grandfather-Father-Son strategy)
- Auto-naming: `{cluster}-{schedule}-{yyyyMMddHHmmss}`

### Kasten K10

K10 uses `Policy` (schedule + retention) → creates `RestorePoint` (backup instance). Retention
is declarative — the policy specifies GFS counts and K10 enforces them by deleting excess
`RestorePoint` objects. Hard limit (`hardRetentionLimit`) forces immediate GC when exceeded.

**Adopted patterns:**
- `hardRetentionLimit` as an absolute ceiling on total backup count
- Separate soft (GFS scheduling) and hard (count ceiling) retention
- Validation webhook to reject schedules with no retention

---

## 4. Retention: Soft vs Hard

### Soft Retention (GFS — Grandfather-Father-Son)

Keeps backups based on time-window buckets:

```
retain:
  last:    5     # always keep last N regardless of age
  hourly:  24    # keep one per hour for last 24 hours
  daily:   7     # keep one per day for last 7 days
  weekly:  4     # keep one per week for last 4 weeks
  monthly: 12    # keep one per month for last 12 months
  yearly:  3     # keep one per year for last 3 years
```

Restic's `forget` command implements this natively. The BackupSchedule controller runs
`restic forget --keep-last N --keep-hourly H ...` after each successful backup.

A `Backup` with `spec.retentionPolicy: soft` is marked `Expired` when the GFS algorithm
determines it falls outside all retention windows. The GC controller then deletes the Expired
Backup object (but may leave the underlying Restic snapshot unless a prune is also run).

### Hard Retention

A `Backup` with `spec.retentionPolicy: hard` is permanently retained until `spec.expiresAt`
is reached or the backup is manually deleted. Hard-retained backups are excluded from GFS
calculation.

`BackupSchedule.spec.hardRetentionLimit` sets an absolute ceiling: if the total count of
`Active` backups for a schedule exceeds this limit, the oldest `Expired` ones are force-deleted
immediately regardless of their `expiresAt`.

---

## 5. GC Strategy

```
Active → Expired (when expiresAt < now OR GFS algorithm drops it)
Expired → Deleted (by GC controller when hardRetentionLimit exceeded OR manual delete)
Active/Expired → NonExistent (periodic probe: backup data missing from destination)
```

GC controller reconciliation loop (runs on BackupSchedule reconcile):
1. List all Backup objects for this schedule
2. Run GFS algorithm on Active set → compute which become Expired
3. Count total Active + Expired: if > hardRetentionLimit, delete oldest Expired
4. For each Expired with expiresAt < now: delete backing Restic snapshot then delete Backup CR
5. Periodic validation (e.g., every 24h): probe Restic repo for each snapshotId → set NonExistent if missing

---

## Sources

- VolSync Restic: https://volsync.readthedocs.io/en/stable/usage/restic/index.html
- VolSync Rclone: https://volsync.readthedocs.io/en/stable/usage/rclone/index.html
- Velero design: https://velero.io/docs/main/how-velero-works/
- Longhorn backup: https://longhorn.io/docs/latest/concepts/#3-backups-and-secondary-storage
- Kasten K10 retention: https://docs.kasten.io/latest/usage/protect.html#retention
- Restic forget: https://restic.readthedocs.io/en/stable/060_forget.html
