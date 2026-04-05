# Backup System Design

## Overview

The backup system is composed of three namespaced CRDs:

| CRD | Purpose |
|---|---|
| `BackupDestination` | Destination repository config (Restic or Rclone) |
| `Backup` | Single backup instance with lifecycle phase |
| `BackupSchedule` | Cron-based trigger with GFS retention policy |

This separation mirrors Velero's `BackupStorageLocation` / `Backup` / `Schedule` model and allows:
- Reusing one destination across multiple clusters and schedules
- Manual one-shot backups without a schedule
- Independent lifecycle tracking per backup instance

---

## CRD: BackupDestination

```
Group:      surrealdb.io
Version:    v1alpha1
Kind:       BackupDestination
Scope:      Namespaced
```

### Spec

```yaml
spec:
  method: restic          # restic | rclone

  restic:
    repositorySecretRef:  # Secret with RESTIC_REPOSITORY, RESTIC_PASSWORD, cloud creds
      name: my-restic-secret
    passwordSecretRef:    # Optional separate secret for RESTIC_PASSWORD only
      name: my-restic-password
    pruneIntervalDays: 14 # How often (days) to run restic forget --prune

  rclone:
    rcloneConfigSecretRef: # Secret with rclone.conf key
      name: my-rclone-config
    destinationPath: "s3:mybucket/surrealdb-backups"
```

Only one of `spec.restic` or `spec.rclone` must be set; they must match `spec.method`.

### Status

```yaml
status:
  ready: true
  lastValidated: "2026-04-05T10:00:00Z"  # Last time the repo was successfully probed
  conditions:
    - type: Ready
      status: "True"
      reason: RepositoryAccessible
      message: "Restic repository is accessible and initialized"
```

### C# Schema

```csharp
[KubernetesEntity(Group = "surrealdb.io", ApiVersion = "v1alpha1", Kind = "BackupDestination")]
[EntityScope(EntityScope.Namespaced)]
public class BackupDestination : CustomKubernetesEntity<BackupDestination.BackupDestinationSpec,
                                                        BackupDestination.BackupDestinationStatus>
{
  public class BackupDestinationSpec
  {
    public BackupMethod Method { get; set; }
    public ResticDestinationSpec? Restic { get; set; }
    public RcloneDestinationSpec? Rclone { get; set; }
  }

  public class ResticDestinationSpec
  {
    public SecretRef? RepositorySecretRef { get; set; }
    public SecretRef? PasswordSecretRef { get; set; }
    public int PruneIntervalDays { get; set; } = 14;
  }

  public class RcloneDestinationSpec
  {
    public SecretRef? RcloneConfigSecretRef { get; set; }
    public string DestinationPath { get; set; } = "";
  }

  public class SecretRef
  {
    public string Name { get; set; } = "";
  }

  public class BackupDestinationStatus
  {
    public bool Ready { get; set; }
    public string? LastValidated { get; set; }
    public List<V1Condition>? Conditions { get; set; }
  }
}
```

---

## CRD: Backup

```
Group:      surrealdb.io
Version:    v1alpha1
Kind:       Backup
Scope:      Namespaced
```

A `Backup` represents a single backup attempt. It is created either manually by the user or
automatically by the `BackupSchedule` controller. Once created, its spec is immutable.

Auto-naming convention (schedule-created): `{cluster}-{schedule}-{yyyyMMddHHmmss}`

### Spec

```yaml
spec:
  clusterRef:
    name: my-surrealdb-cluster   # SurrealDbCluster in the same namespace

  destinationRef:
    name: my-backup-destination  # BackupDestination in the same namespace

  scheduleRef:                   # Optional; set by BackupSchedule controller
    name: my-backup-schedule

  expiresAt: "2026-05-05T00:00:00Z"  # Optional; null = keep until manually deleted

  retentionPolicy: soft          # soft | hard
```

### Status

```yaml
status:
  phase: Active          # Waiting | InProgress | Active | Failed | Expired | NonExistent

  startedAt: "2026-04-05T02:00:00Z"
  completedAt: "2026-04-05T02:08:32Z"

  sizeBytes: 1073741824  # Size of the backup data at destination

  snapshotId: "abc12345"  # Restic snapshot ID or rclone path suffix

  message: "Backup completed successfully"
```

### Phase Transitions

```
[Created] → Waiting
Waiting   → InProgress  (operator starts VolSync trigger)
InProgress→ Active      (VolSync reports success)
InProgress→ Failed      (VolSync reports failure or timeout)
Active    → Expired     (expiresAt < now, OR GFS algorithm drops it)
Active    → NonExistent (periodic probe: snapshotId missing from repo)
Expired   → [Deleted]   (GC: hardRetentionLimit exceeded or expiresAt reached)
```

`Failed` is terminal but the Backup CR is retained for audit. The schedule controller
may create a replacement.

### C# Schema

```csharp
[KubernetesEntity(Group = "surrealdb.io", ApiVersion = "v1alpha1", Kind = "Backup")]
[EntityScope(EntityScope.Namespaced)]
public class Backup : CustomKubernetesEntity<Backup.BackupSpec, Backup.BackupStatus>
{
  public class BackupSpec
  {
    public ResourceRef ClusterRef { get; set; } = new();
    public ResourceRef DestinationRef { get; set; } = new();
    public ResourceRef? ScheduleRef { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public RetentionPolicy RetentionPolicy { get; set; } = RetentionPolicy.Soft;
  }

  public class ResourceRef
  {
    public string Name { get; set; } = "";
  }

  public class BackupStatus
  {
    public BackupPhase Phase { get; set; } = BackupPhase.Waiting;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public long? SizeBytes { get; set; }
    public string? SnapshotId { get; set; }
    public string? Message { get; set; }
  }
}
```

---

## CRD: BackupSchedule

```
Group:      surrealdb.io
Version:    v1alpha1
Kind:       BackupSchedule
Scope:      Namespaced
```

A `BackupSchedule` watches a cron expression and creates `Backup` objects on each trigger.
It also runs the GFS retention algorithm and enforces `hardRetentionLimit`.

### Spec

```yaml
spec:
  clusterRef:
    name: my-surrealdb-cluster

  destinationRef:
    name: my-backup-destination

  schedule: "0 2 * * *"        # Cron expression (UTC)

  retain:
    last: 5                    # Always keep last N backups
    hourly: 24
    daily: 7
    weekly: 4
    monthly: 12
    yearly: 3

  hardRetentionLimit: 50       # Absolute max total backups (Active + Expired); triggers GC

  backupTemplate:              # Template applied to auto-created Backup objects
    spec:
      retentionPolicy: soft
      # expiresAt is computed by the schedule controller from GFS windows
```

### Status

```yaml
status:
  lastBackupTime: "2026-04-05T02:00:00Z"
  nextBackupTime: "2026-04-06T02:00:00Z"
  activeBackups: 7
  expiredBackups: 2
  conditions:
    - type: Ready
      status: "True"
      reason: ScheduleActive
      message: "Schedule is active and last backup succeeded"
```

### C# Schema

```csharp
[KubernetesEntity(Group = "surrealdb.io", ApiVersion = "v1alpha1", Kind = "BackupSchedule")]
[EntityScope(EntityScope.Namespaced)]
public class BackupSchedule : CustomKubernetesEntity<BackupSchedule.BackupScheduleSpec,
                                                     BackupSchedule.BackupScheduleStatus>
{
  public class BackupScheduleSpec
  {
    public ResourceRef ClusterRef { get; set; } = new();
    public ResourceRef DestinationRef { get; set; } = new();
    public string Schedule { get; set; } = "0 2 * * *";
    public RetainSpec Retain { get; set; } = new();
    public int HardRetentionLimit { get; set; } = 50;
    public BackupTemplateSpec? BackupTemplate { get; set; }
  }

  public class ResourceRef
  {
    public string Name { get; set; } = "";
  }

  public class RetainSpec
  {
    public int? Last { get; set; }
    public int? Hourly { get; set; }
    public int? Daily { get; set; }
    public int? Weekly { get; set; }
    public int? Monthly { get; set; }
    public int? Yearly { get; set; }
  }

  public class BackupTemplateSpec
  {
    public BackupSpecTemplate Spec { get; set; } = new();
  }

  public class BackupSpecTemplate
  {
    public RetentionPolicy RetentionPolicy { get; set; } = RetentionPolicy.Soft;
  }

  public class BackupScheduleStatus
  {
    public string? LastBackupTime { get; set; }
    public string? NextBackupTime { get; set; }
    public int ActiveBackups { get; set; }
    public int ExpiredBackups { get; set; }
    public List<V1Condition>? Conditions { get; set; }
  }
}
```

---

## Freeze / Consistency Strategy

### RocksDB Backend

1. Operator sets Deployment replicas to 0 (write quiesce) — or calls a future SurrealDB
   checkpoint API if one is available
2. Operator creates/updates VolSync `ReplicationSource` with `trigger.manual: true` to start
   an immediate backup
3. VolSync uses `copyMethod: Snapshot` (CSI VolumeSnapshot) if available, else `Clone`
4. After VolSync reports `lastSyncTime` updated, operator sets Deployment replicas back
5. Backup `status.snapshotId` is set from `ReplicationSource.status.lastSnapshotId`

This ensures the backup is crash-consistent. A quiesce-then-snapshot approach gives a
clean checkpoint at the cost of brief unavailability.

### TiKV Backend

TiKV consistency requires coordinated snapshot across all PD + TiKV nodes. Options:

1. **TiDB Operator Backup CR (preferred):** Create a `pingcap.com/v1alpha1/Backup` object that
   targets the `TidbCluster`. TiDB Operator's BR tool handles consistent cluster snapshot to S3.
   The `BackupDestination` Restic config is translated to a BR-compatible S3 config.

2. **Simultaneous CSI VolumeSnapshots (fallback):** Create `VolumeSnapshot` objects for all
   TiKV PVCs at the same time. CSI storage systems typically serialize this, so cross-PVC
   consistency is storage-dependent.

3. **VolSync per PVC (weakest):** Each PVC backed up independently. No cross-PVC ordering.
   Use only when neither option above is available.

The operator checks for TiDB Operator CRD availability at runtime and selects the best strategy.

### Memory Backend

Memory backend has no persistent PVCs. The operator immediately sets:
```
status.phase = NonExistent
status.message = "Backup not supported for memory backend"
```

---

## GC / Retention Lifecycle

```
BackupSchedule controller (reconcile on cron tick):
  1. Create new Backup CR with auto-name {cluster}-{schedule}-{timestamp}
  2. List all Backup CRs with scheduleRef = this schedule
  3. Run GFS algorithm over Active set:
       For each bucket (last, hourly, daily, weekly, monthly, yearly):
         Keep the N most recent in that bucket; mark excess as Expired
  4. Count Active + Expired:
       If total > hardRetentionLimit:
         Sort Expired oldest-first; delete oldest until total <= hardRetentionLimit
  5. For each Expired with expiresAt < now:
       Delete Restic snapshot (restic forget <snapshotId> --prune)
       Delete Backup CR

Backup controller (reconcile on Backup CR):
  Waiting    → start VolSync trigger → InProgress
  InProgress → poll VolSync status  → Active (success) or Failed (error/timeout)
  Active     → periodic probe (every 24h):
                 if snapshotId missing from repo → NonExistent
  Expired    → delete when GC pass runs

BackupDestination controller (reconcile on BackupDestination CR):
  On create/update: probe repo (restic snapshots --json) → set Ready condition
  Every 6h: re-validate
```

---

## Auto-Naming

Schedule-created Backup names follow the pattern:
```
{clusterRef.name}-{scheduleRef.name}-{yyyyMMddHHmmss}
```
Example: `prod-db-nightly-20260405020000`

Names are truncated to 63 characters (Kubernetes name limit) if necessary, keeping the
timestamp suffix intact (last 15 chars) and truncating the prefix.

---

## Example YAML

```yaml
apiVersion: surrealdb.io/v1alpha1
kind: BackupDestination
metadata:
  name: s3-restic
  namespace: surrealdb
spec:
  method: restic
  restic:
    repositorySecretRef:
      name: restic-s3-config
    pruneIntervalDays: 14
---
apiVersion: surrealdb.io/v1alpha1
kind: BackupSchedule
metadata:
  name: nightly
  namespace: surrealdb
spec:
  clusterRef:
    name: prod-db
  destinationRef:
    name: s3-restic
  schedule: "0 2 * * *"
  retain:
    last: 5
    daily: 7
    weekly: 4
    monthly: 12
  hardRetentionLimit: 30
---
apiVersion: surrealdb.io/v1alpha1
kind: Backup
metadata:
  name: prod-db-manual-20260405
  namespace: surrealdb
spec:
  clusterRef:
    name: prod-db
  destinationRef:
    name: s3-restic
  retentionPolicy: hard
```
