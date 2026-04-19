# 13 — Velero Migration Plan

> Strategic migration of the SurrealDB Operator backup subsystem from VolSync (PVC-level
> Restic/Rclone replication) to Velero (cluster-aware Backup/Restore with CSI snapshots and
> file-system backup via Kopia).
>
> **Status**: Executed (2026-04). The legacy VolSync research docs (`04-volsync-backup.md`
> and `11-juicefs-volsync-backup.md`) were removed in the same cleanup. This document is
> retained as the historical record of how the migration was structured and decided.

---

## 0. Decision Drivers and Principles

### Principles

1. **Lean on upstream where possible**: Velero already implements scheduling, retention (TTL),
   pre/post hooks, and cross-PVC consistency. Stop re-implementing these in our controllers.
2. **Conditions-only status**: keep the existing condition-based model — Velero exposes a
   `phase` enum, but our public surface remains conditions (`Synchronizing`, `Complete`,
   `Failed`, `Expired`, `DataVerified`).
3. **External CRDs are stubs only**: never own Velero's `velero.io` CRDs. Only model fields
   we read or write.
4. **Workaround the K8s client serialization bug once**: every Velero stub must be patched
   via `IKubernetes.CustomObjects.PatchNamespacedCustomObjectAsync`, exactly as we do today
   for VolSync `copyMethod`.
5. **Backwards-compatible spec where it costs nothing**: keep `Backup`/`BackupSchedule`/
   `BackupDestination` CRDs and field names that still make sense. Drop only what no longer
   maps.

### Decision drivers (top 3)

1. **Operational simplicity**: Velero's BSL/VSL model centralises repo config; we eliminate
   the per-Backup ReplicationSource sprawl (1 RS per TiKV PVC).
2. **Cross-PVC consistency for TiKV**: Velero takes a snapshot set across all PVCs in one
   API call (`spec.snapshotMoveData=true` + label selector). VolSync runs N independent
   syncs with no consistency guarantee.
3. **Fewer freeze hacks**: Velero's pre/post pod hooks (and FSB exec hooks) replace our
   "scale Deployment to 0, snapshot, scale back" dance for RocksDB.

### Viable options considered

| Option | Verdict |
|--------|---------|
| **A. Velero with file-system backup (Kopia)** | **Chosen.** Works with JuiceFS (S3-compatible, no CSI snapshot driver needed). Plugin: `velero-plugin-for-aws`. |
| **B. Velero with CSI VolumeSnapshots** | Rejected for now — k0s default storage doesn't ship a snapshot-capable CSI driver. Keep as Phase 5 follow-up when the cluster gains one. |
| C. Stay on VolSync + add cross-PVC consistency in our controller | Rejected — duplicates Velero's reason to exist; quiesce orchestration becomes non-trivial. |
| D. Restic-direct (no operator integration) | Rejected — loses K8s-native scheduling, retention, and observability. |

**Why A over B**: JuiceFS S3 gateway is already running; no CSI snapshot driver is installed;
Kopia (Velero's default FSB engine since v1.12) writes directly to S3, mirroring our current
Restic flow but with cluster-aware orchestration.

---

## 1. Target Architecture

```
┌──────────────────────────────────────────────────────────────────┐
│                         Kubernetes Cluster                        │
│                                                                  │
│  ┌────────────────────────────────────────┐                      │
│  │       SurrealDB Operator               │                      │
│  │                                        │   ┌───────────────┐  │
│  │  BackupDestinationController ─────────►│──►│ velero.io     │  │
│  │  BackupController                      │   │ BackupStorage │  │
│  │  BackupScheduleController              │   │ Location (BSL)│  │
│  │                                        │   ├───────────────┤  │
│  │  (writes velero.io/Backup,             │──►│ velero.io     │  │
│  │   velero.io/Schedule,                  │   │ Backup        │  │
│  │   velero.io/BackupStorageLocation;     │──►│ Schedule      │  │
│  │   reads only)                          │   └───────────────┘  │
│  └────────────────────────────────────────┘            │          │
│                                                       ▼          │
│                                       ┌──────────────────────┐   │
│                                       │ Velero server         │   │
│                                       │ (velero ns)           │   │
│                                       │ + node-agent DS       │   │
│                                       │ (formerly restic DS)  │   │
│                                       └──────────────────────┘   │
│                                                  │                │
│                                                  ▼                │
│                                  ┌──────────────────────────┐    │
│                                  │ JuiceFS S3 gateway        │    │
│                                  │ juicefs-s3-gateway:9000   │    │
│                                  │ bucket=myjfs              │    │
│                                  └──────────────────────────┘    │
└──────────────────────────────────────────────────────────────────┘
```

**Key shift**: our operator becomes a thin policy layer. We translate user intent
(`SurrealDb.io/Backup` for SurrealDB cluster X) into Velero CRs, watch their status, and
mirror it back as conditions. Velero owns: snapshot orchestration, file-system backup,
storage location, retention TTL, and cleanup.

---

## 2. Schema Migration

### 2.1 SurrealDbCluster — UNCHANGED

No spec or status changes. The cluster CR is independent of the backup mechanism.

### 2.2 BackupDestination — KEEP, REPLACE SPEC

**Semantic shift**: a BackupDestination becomes a thin wrapper around a Velero
`BackupStorageLocation` (BSL). The operator creates and owns the BSL; users only
reference it via `BackupDestination`.

**Drop**:
- `spec.method` (`restic` / `rclone` enum) — Velero only supports its own object-store
  abstractions
- `spec.restic.{repositorySecretRef, passwordSecretRef, pruneIntervalDays}`
- `spec.rclone.{rcloneConfigSecretRef, destinationPath}`

**Keep**:
- `status.ready` (bool) — now reflects BSL `phase=Available`
- `status.lastValidated`
- `status.conditions` — `Ready=True/False` mirror

**Add**:
- `spec.provider` — defaults to `aws` (works for any S3-compatible endpoint including JuiceFS)
- `spec.bucket` (string, required) — e.g. `myjfs`
- `spec.prefix` (string, optional) — sub-path inside the bucket, e.g. `surrealdb/`
- `spec.config` (map<string,string>) — passed verbatim to BSL `spec.config`. For JuiceFS:
  ```yaml
  config:
    region: minio
    s3ForcePathStyle: "true"
    s3Url: http://juicefs-s3-gateway.juicefs:9000
  ```
- `spec.credentialSecretRef` (`{name: string, key: string}`) — Secret containing an
  AWS-style credentials file (`[default]\naws_access_key_id=...\naws_secret_access_key=...`).
  Operator copies this into the `velero` namespace as part of BSL provisioning.
- `spec.backupSyncPeriod` (duration string, default `1m`) — BSL spec field
- `status.bslName` (string) — name of the owned BSL in the Velero namespace
- `status.phase` (string) — pass-through of Velero BSL `phase` (`Available` / `Unavailable`)

### 2.3 Backup — KEEP, REMAP SEMANTICS

A `surrealdb.io/Backup` becomes a Velero `Backup` request scoped to a specific cluster's
resources (Deployment + PVCs + Secrets), with the BSL chosen via `destinationRef`.

**Drop**:
- nothing from the spec — `clusterRef`, `destinationRef`, `scheduleRef`, `expiresAt`,
  `retentionPolicy` all carry over
- `status.snapshotId` is **repurposed**, not dropped — now holds the Velero `Backup` name
  (e.g. `clusterX-bak-1-abc123`)

**Keep**:
- `spec.clusterRef` — same meaning
- `spec.destinationRef` — same meaning, points at our BackupDestination
- `spec.scheduleRef` — same meaning (back-pointer for owned-by-schedule lookups)
- `spec.expiresAt` — translated into Velero's `spec.ttl` (Velero deletes data after TTL,
  but we still drive the CR `Expired` condition for our own GFS pass)
- `spec.retentionPolicy` (`soft`/`hard`) — same meaning, drives our GFS pass
- `status.startedAt`, `status.completedAt`, `status.sizeBytes`, `status.message`, `status.conditions`

**Add**:
- `status.veleroBackupName` — name of the Velero `Backup` CR we created (in the `velero` ns)
- `status.veleroPhase` — pass-through of Velero `phase` (`InProgress`/`Completed`/`Failed`/
  `PartiallyFailed`/`Deleting`)
- `status.warnings`, `status.errors` (counts) — surfaced from Velero status
- `status.itemsBackedUp`, `status.totalItems` — surfaced from Velero status

**Condition mapping** (no API surface change for users):

| Our condition | Trigger |
|---------------|---------|
| `Synchronizing=True` | Velero `phase ∈ {New, InProgress}` |
| `Complete=True` | Velero `phase=Completed` |
| `Failed=True` | Velero `phase ∈ {Failed, PartiallyFailed, FailedValidation}` |
| `Expired=True` | Our GFS pass marks it (Velero TTL also handles cleanup; we coordinate) |
| `DataVerified=True/False` | Periodic check that the Velero Backup CR still exists in `velero` ns AND its `phase=Completed` |

### 2.4 BackupSchedule — KEEP, REMAP SEMANTICS

Two implementation choices, both compatible:

**Option (a) — preferred**: We create one `velero.io/Schedule` per BackupSchedule and let
Velero do the cron triggering. We then watch the Velero Backups it spawns and reflect each
one as a `surrealdb.io/Backup` CR (so our retention/GC pipeline still applies).

**Option (b)**: Keep our cron logic (Cronos) and only create `velero.io/Backup` instances
on each tick. Loses Velero's missed-trigger handling but keeps all logic in our controller.

**Choosing (a)** because Velero gives us schedule pause/resume, missed-trigger handling,
and a single cluster-wide `velero schedule get` view. Our controller becomes a status-mirror
plus retention/GC.

**Drop**: nothing from the spec.

**Keep all spec fields**:
- `clusterRef`, `destinationRef`, `schedule` (cron), `retain` (GFS spec),
  `hardRetentionLimit`, `backupTemplate.spec.retentionPolicy`

**Add**:
- `status.veleroScheduleName` — name of the owned Velero Schedule CR
- `status.lastVeleroBackupName` — most recent Velero Backup spawned by the schedule
- `status.observedScheduleVersion` — generation of our spec last applied to Velero

**Condition mapping**:
- `Ready=True` when the Velero Schedule exists and `phase=Enabled`
- `Ready=False` reasons: `InvalidCron` (parse error), `ScheduleMissing`, `ScheduleSuspended`

### 2.5 New external CRD stubs (under `SurrealDb.Operator.Crd/External/`)

| Stub class | Group / version / kind | Fields modelled (subset) |
|------------|------------------------|--------------------------|
| `VeleroBackup` | `velero.io/v1/Backup` | spec: `includedNamespaces[]`, `includedResources[]`, `labelSelector`, `snapshotVolumes`, `defaultVolumesToFsBackup`, `ttl` (string duration), `storageLocation`, `hooks.resources[]`. status: `phase`, `startTimestamp`, `completionTimestamp`, `expiration`, `progress.{itemsBackedUp,totalItems}`, `warnings`, `errors` |
| `VeleroSchedule` | `velero.io/v1/Schedule` | spec: `schedule` (cron), `template` (a full `BackupSpec`), `paused`. status: `phase`, `lastBackup` (timestamp), `validationErrors[]` |
| `VeleroBackupStorageLocation` | `velero.io/v1/BackupStorageLocation` | spec: `provider`, `objectStorage.{bucket,prefix}`, `config` (map), `credential.{name,key}`, `default`, `backupSyncPeriod`. status: `phase`, `lastSyncedTime`, `lastValidationTime`, `message` |
| `VeleroDeleteBackupRequest` (optional, for Phase 4) | `velero.io/v1/DeleteBackupRequest` | spec: `backupName`. status: `phase`, `errors[]` |

All stubs:
- inherit `CustomKubernetesEntity<TSpec, TStatus>`
- self-initialise `ApiVersion`/`Kind` in their constructor (KubeOps generators don't cover
  external CRDs)
- live in `SurrealDb.Operator.Crd/External/Velero/`

**Hook spec sub-tree** for `VeleroBackup.spec.hooks.resources[]`:
```csharp
public class HookResource {
  public string? Name { get; set; }
  public List<string>? IncludedNamespaces { get; set; }
  public LabelSelector? LabelSelector { get; set; }
  public List<HookSpec>? Pre { get; set; }
  public List<HookSpec>? Post { get; set; }
}
public class HookSpec {
  public ExecHook? Exec { get; set; }
}
public class ExecHook {
  public string? Container { get; set; }
  public List<string>? Command { get; set; }
  public string? OnError { get; set; }   // "Continue" | "Fail"
  public string? Timeout { get; set; }   // duration
}
```

### 2.6 Files to delete

- `SurrealDb.Operator.Crd/External/ReplicationSource.cs` — VolSync stub, no longer needed
  after Phase 2 ships.
- `docs/research/04-volsync-backup.md`, `docs/research/11-juicefs-volsync-backup.md` —
  superseded by this document. Mark as `(Archived)` rather than git-rm to preserve research
  history.

---

## 3. Controller Redesign

### 3.1 BackupDestinationController

**State machine**: unchanged shape (single Reconcile → Validate → status update), but the
"validate" step expands.

```
Reconcile
 ├── 1. Resolve credential Secret in caller's namespace.
 ├── 2. Mirror Secret into "velero" namespace as "{destName}-creds"
 │      (idempotent; updated on credential rotation).
 ├── 3. Build BackupStorageLocation:
 │      - name:           "{ns}-{destName}"  (must be unique cluster-wide)
 │      - namespace:      "velero"
 │      - spec.provider:  spec.provider (default "aws")
 │      - spec.objectStorage.{bucket, prefix}
 │      - spec.config:    spec.config (passthrough)
 │      - spec.credential.{name="{destName}-creds", key=spec.credentialSecretRef.key}
 │      - spec.backupSyncPeriod: spec.backupSyncPeriod
 │      - ownerReferences: BackupDestination (cross-namespace owner refs DON'T cascade-
 │        delete; we add a finalizer instead — see 3.5)
 ├── 4. Apply BSL via IKubernetesClient (Create or Update via SSA / merge patch).
 │      Required: PatchNamespacedCustomObjectAsync to ensure spec.config map is preserved
 │      (KubernetesClient bug for external CRDs — see CLAUDE.md).
 ├── 5. Read back BSL.status.phase.
 ├── 6. status.bslName = built name; status.phase = BSL phase;
 │      status.ready = (phase == "Available"); update Ready condition accordingly.
 └── 7. Requeue 60s while phase != Available; 5min once Available.
```

**Velero CRs created/watched**:
- creates: `BackupStorageLocation`, mirrored Secret in `velero` ns
- watches: `BackupStorageLocation` (status pass-through)

**RBAC additions**: `velero.io/v1/backupstoragelocations` get/list/create/update/patch/delete;
`Secret` create/update in `velero` namespace (cluster-scoped role binding limited to that ns).

### 3.2 BackupController

**State machine** (kept conditions-based; phases below describe internal transitions):

```
ReconcileAsync
 │
 ├── Terminal states: Failed, Expired → requeue NormalRequeue (5m)
 │
 ├── Complete: ReconcileActiveAsync
 │     ├── if expiresAt < now → set Expired, requeue 5m
 │     ├── VerifyBackupDataAsync:
 │     │     ├── Get velero.io/Backup status.veleroBackupName from velero ns
 │     │     ├── if missing → DataVerified=False (SnapshotNotFound)
 │     │     ├── if phase != Completed → DataVerified=False (SnapshotIncomplete)
 │     │     └── else → DataVerified=True (SnapshotExists)
 │     └── requeue 5m
 │
 ├── Synchronizing: ReconcileInProgressAsync
 │     ├── timeout (1h since startedAt) → mark Failed, fire DeleteBackupRequest
 │     ├── Get velero Backup; map phase → conditions:
 │     │     Completed       → CompleteBackupAsync
 │     │     Failed/PFailed  → FailAsync(reason from velero status.failureReason)
 │     │     InProgress/New  → keep Synchronizing, requeue 30s
 │     └── PartiallyFailed treated as Failed (we can revisit if too aggressive)
 │
 ├── startedAt set but no Synchronizing condition: RecoverInFlightBackupAsync
 │     └── lookup velero Backup by name; resume condition mapping
 │
 └── Initial: ReconcileWaitingAsync
       ├── Resolve BackupDestination → ensure status.ready=True
       ├── Resolve SurrealDbCluster → reject Memory backend
       ├── Compute Velero Backup name = "{namespace}-{name}-{shortHash}"
       │     (must fit Velero's name constraints; use first 8 chars of SHA1 of UID)
       ├── Build velero.io/Backup spec (see "Backup spec assembly" below)
       ├── Create in velero namespace via raw IKubernetes (custom objects API)
       ├── Set Synchronizing=True, startedAt, status.veleroBackupName
       └── Commit status, requeue 30s
```

**Backup spec assembly** (per backend):

| Backend | `includedNamespaces` | `labelSelector` | `defaultVolumesToFsBackup` | `hooks` |
|---------|----------------------|-----------------|----------------------------|---------|
| **RocksDb** | [SurrealDbCluster ns] | `app.kubernetes.io/instance={cluster}` (matches Deployment, Service, ConfigMap, Secret, PVC) | `true` (Kopia FSB) | Pre-hook on the SurrealDB pod: `[surreal, export, --output, /tmp/quiesce.marker]` (cheap no-op that fences writes); the operator-installed quiesce can also use `kill -STOP 1` then `kill -CONT 1`. **Alternative & simpler**: do not register a pre-hook; instead have BackupController scale Deployment to 0 *before* creating the velero.io/Backup, then scale back after Completed. This mirrors today's behaviour and avoids hook-on-pause races. **Decision: keep scale-to-0 in our controller** — Velero hooks run *inside* the live pod, but RocksDB needs the LOCK file released entirely. |
| **TiKV** | [SurrealDbCluster ns] | `pingcap.com/cluster={tidb-cluster-name}` plus a second label selector via `orLabelSelectors` for the SurrealDB Deployment/Secret | `true` | No quiesce hook needed: TiKV is a distributed KV store; PD coordinates raft consistency across replicas. We accept "crash-consistent" snapshots for now (acceptable for the existing best-effort guarantee). **Future**: register a pre-hook on the PD pod that runs `pd-ctl scheduler add evict-leader-scheduler-{store-id}` to drain leadership; out of scope for this migration. |
| **Memory** | n/a — Webhook denies; controller also denies as defence-in-depth | n/a | n/a | n/a |

**Why scale-to-0 stays for RocksDB**: Velero hooks `exec` inside running containers. Our
RocksDB pod *is* the writer; we cannot snapshot the PVC consistently while it holds the LOCK
file. Scaling the Deployment to 0 (then re-scaling) is the proven pattern from today's
controller. We refactor it but do not delete it.

**One Velero Backup per surrealdb.io/Backup** — replaces today's "N ReplicationSources per
TiKV PVC". This is the single biggest behavioural improvement: cross-PVC consistency, a
single object to track, and Velero handles per-PVC FSB internally.

**Velero CRs created/watched**:
- creates: `velero.io/Backup` (in `velero` ns)
- creates on failure-cleanup paths: `velero.io/DeleteBackupRequest`
- watches: `velero.io/Backup` (poll-based via reconcile requeue, no informer needed since
  Velero CRDs aren't in our entity registry)

### 3.3 BackupScheduleController

**State machine**:

```
Reconcile
 ├── 1. Parse spec.schedule (Cronos for syntax validation only — Velero will execute it).
 │      On parse error: SetCondition(Ready=False, InvalidSchedule), requeue MaxRequeue.
 ├── 2. EnsureVeleroScheduleAsync:
 │      ├── Build velero.io/Schedule:
 │      │     spec.schedule: spec.schedule
 │      │     spec.template: a velero.io/BackupSpec (same content as 3.2 builder, but
 │      │                    parameterised: cluster discovered fresh on each velero tick)
 │      │     spec.paused:   false (we don't expose pause yet)
 │      ├── Create or Update via IKubernetes raw client (PatchNamespacedCustomObjectAsync
 │      │   to dodge serialisation drops on the template field).
 │      └── status.veleroScheduleName = built name
 ├── 3. SyncBackupCRsFromVeleroAsync:
 │      ├── List velero.io/Backups with label velero.io/schedule-name={veleroScheduleName}
 │      ├── For each Velero Backup not yet mirrored:
 │      │     Create surrealdb.io/Backup CR with:
 │      │       label surrealdb.io/schedule={our schedule name}
 │      │       owner ref → BackupSchedule
 │      │       spec.scheduleRef = our schedule
 │      │       status.veleroBackupName = velero backup's name
 │      │       Synchronizing=True if velero phase ∈ {New, InProgress}
 │      │       Complete=True if velero phase = Completed
 │      └── Conditions on the new CR are populated by BackupController on its next pass.
 ├── 4. RunRetentionPassAsync:  (UNCHANGED logic — operates on surrealdb.io/Backup CRs)
 │      ├── Mark expired: Complete + spec.expiresAt < now → Expired
 │      ├── GFS keep-set (last/hourly/daily/weekly/monthly/yearly) → mark non-keep as Expired
 │      ├── Delete data-missing CRs (DataVerified=False)
 │      └── HardRetentionLimit enforcement (oldest Expired first, then oldest Active)
 ├── 5. PropagateExpirationToVeleroAsync:
 │      For each Expired surrealdb.io/Backup, create velero.io/DeleteBackupRequest
 │      (idempotent; if a DeleteBackupRequest already exists for that veleroBackupName,
 │      skip). This actually frees data in the BSL.
 ├── 6. status.{lastBackupTime, nextBackupTime} ← read from velero.io/Schedule.status
 │      and ListBackups(); status.{activeBackups, expiredBackups} computed as today.
 └── 7. Requeue: min(60s, time-until-next-velero-tick).
```

**Velero CRs created/watched**:
- creates: `velero.io/Schedule`, `velero.io/DeleteBackupRequest`
- reads: `velero.io/Backup` (list by `velero.io/schedule-name=` label)

### 3.4 SurrealDbClusterController

**No changes**. Backup is fully decoupled (already true today).

### 3.5 Cross-namespace cleanup (finalizers)

Cross-namespace owner references do **not** trigger garbage collection in Kubernetes.
Velero CRs live in the `velero` namespace; our CRs live in the user's namespace. Therefore:

- Add `surrealdb.io/backup-finalizer` to every `surrealdb.io/Backup` we create. On
  `DeletedAsync`, fire a `velero.io/DeleteBackupRequest`, wait for completion, then
  remove the finalizer.
- Add `surrealdb.io/schedule-finalizer` to every `surrealdb.io/BackupSchedule`. On
  `DeletedAsync`, delete the owned `velero.io/Schedule`, then cascade-delete owned
  `surrealdb.io/Backup` CRs (which trigger their own finalizers above).
- Add `surrealdb.io/destination-finalizer` to every `surrealdb.io/BackupDestination`.
  On `DeletedAsync`: refuse deletion if any `surrealdb.io/Backup` references it; otherwise
  delete the owned BSL and the mirrored credential Secret.

### 3.6 Webhooks

Update `SurrealDbClusterValidationWebhook`, `BackupValidationWebhook`,
`BackupScheduleValidationWebhook`, `BackupDestinationValidationWebhook`:

- Replace VolSync CRD probe (`ReplicationSource`) with Velero CRD probes
  (`VeleroBackupStorageLocation` for destination; `VeleroBackup` for backup; `VeleroSchedule`
  for schedule).
- Update error messages: "Velero is not installed" instead of "VolSync is not installed".
- `BackupDestinationValidationWebhook` validates the new shape: `provider` non-empty,
  `bucket` non-empty, `credentialSecretRef.{name,key}` resolves to an existing Secret with
  the named key, `config` does not contain reserved keys (`bucket`, `prefix`).
- Memory-backend rejection in `BackupValidationWebhook` stays unchanged.

---

## 4. Velero Installation Prep

### 4.1 Install on k0s

```bash
# 1. Add Helm repo (cluster admin)
helm repo add vmware-tanzu https://vmware-tanzu.github.io/helm-charts
helm repo update

# 2. Create velero namespace + cloud-credentials Secret pointing at JuiceFS
kubectl create namespace velero
cat > /tmp/velero-creds <<'EOF'
[default]
aws_access_key_id=admin
aws_secret_access_key=12345678
EOF
kubectl create secret generic cloud-credentials \
  --namespace velero \
  --from-file=cloud=/tmp/velero-creds
rm /tmp/velero-creds

# 3. Install Velero via Helm (preferred over `velero install` CLI for reproducibility)
helm install velero vmware-tanzu/velero \
  --namespace velero \
  --version 8.x \
  --set initContainers[0].name=velero-plugin-for-aws \
  --set initContainers[0].image=velero/velero-plugin-for-aws:v1.10.0 \
  --set initContainers[0].volumeMounts[0].mountPath=/target \
  --set initContainers[0].volumeMounts[0].name=plugins \
  --set configuration.backupStorageLocation[0].name=default \
  --set configuration.backupStorageLocation[0].provider=aws \
  --set configuration.backupStorageLocation[0].bucket=myjfs \
  --set configuration.backupStorageLocation[0].config.region=minio \
  --set configuration.backupStorageLocation[0].config.s3ForcePathStyle=true \
  --set configuration.backupStorageLocation[0].config.s3Url=http://juicefs-s3-gateway.juicefs:9000 \
  --set credentials.existingSecret=cloud-credentials \
  --set deployNodeAgent=true \
  --set configuration.uploaderType=kopia \
  --set configuration.defaultVolumesToFsBackup=true
```

Notes:
- `--set deployNodeAgent=true` deploys the node-agent DaemonSet (formerly the `restic`
  DaemonSet pre-v1.10) — required for FSB. One pod per node, runs as privileged with
  `hostPath` access to `/var/lib/kubelet/pods`.
- `velero-plugin-for-aws` works for any S3-compatible endpoint, including JuiceFS S3
  gateway. The plugin honours `s3Url` for non-AWS endpoints and `s3ForcePathStyle=true`
  for path-style addressing (required by JuiceFS gateway).
- The `default` BSL created by Helm is fine for cluster-wide testing; our operator creates
  per-`BackupDestination` BSLs alongside it.

### 4.2 Plugin choice

**Chosen**: `velero/velero-plugin-for-aws:v1.10.0` (matches Velero 1.14+).

**Why**: it's the only plugin that supports arbitrary S3-compatible endpoints out of the
box. Other options:
- `velero-plugin-for-csi` — required only when using CSI VolumeSnapshots (not our path).
- `velero-plugin-for-microsoft-azure`, `-for-gcp` — irrelevant.

**No CSI driver / VolumeSnapshotter installed** in Phase 1. Phase 5 follow-up considers
adding `kubernetes-csi/external-snapshotter` and a snapshot-capable CSI driver
(e.g. `topolvm`, `openebs-zfs-localpv`) for faster TiKV backups.

### 4.3 node-agent DaemonSet

Deployed by Helm via `deployNodeAgent=true`. Verify:

```bash
kubectl -n velero get daemonset node-agent
kubectl -n velero get pods -l name=node-agent
```

Expected: one Ready pod per node. node-agent runs Kopia (or Restic if `uploaderType=restic`)
inside its container; mounts target PVCs via the kubelet's pod directory at `/host_pods`.

### 4.4 RBAC additions for our operator

Add to `KubernetesExtensions` (or a new `VeleroRbac.cs` for clarity):

```csharp
[EntityRbac(typeof(VeleroBackup), Verbs = RbacVerb.All)]
[EntityRbac(typeof(VeleroSchedule), Verbs = RbacVerb.All)]
[EntityRbac(typeof(VeleroBackupStorageLocation), Verbs = RbacVerb.All)]
[EntityRbac(typeof(VeleroDeleteBackupRequest), Verbs = RbacVerb.All)]
// Read access to mirror Velero status — same resources, sufficient via the All verb.
// Cross-namespace operations require ClusterRole + ClusterRoleBinding (KubeOps emits
// these by default for [EntityRbac] on cluster-scoped or namespaced-with-`*` namespaces).
[EntityRbac(typeof(V1Secret), Verbs = RbacVerb.Get | RbacVerb.List | RbacVerb.Create |
                                       RbacVerb.Update | RbacVerb.Patch)]
```

Plus a manual ClusterRole for the `velero` namespace operations:

```yaml
# deploy/kustomize/base/rbac/velero-access.yaml
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRole
metadata:
  name: surrealdb-operator-velero
rules:
  - apiGroups: ["velero.io"]
    resources: ["backups", "schedules", "backupstoragelocations", "deletebackuprequests"]
    verbs: ["get", "list", "watch", "create", "update", "patch", "delete"]
  - apiGroups: [""]
    resources: ["secrets"]
    verbs: ["get", "create", "update", "patch"]
    # narrowed to the velero namespace by the binding below
---
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRoleBinding
metadata:
  name: surrealdb-operator-velero
subjects:
  - kind: ServiceAccount
    name: surrealdb-operator
    namespace: surrealdb-operator-system
roleRef:
  kind: ClusterRole
  name: surrealdb-operator-velero
  apiGroup: rbac.authorization.k8s.io
```

(Secret access is intentionally cluster-scoped here because the operator must write to
both the user namespace and the `velero` namespace. If tighter scoping is required, split
into a namespaced RoleBinding in `velero` plus the existing per-namespace permissions.)

---

## 5. Test Migration

### 5.1 Unit tests

Per controller, replace VolSync mocks with Velero mocks. Key NSubstitute setups:

- `BackupDestinationControllerTests`:
  - Mock `IKubernetesClient.GetAsync<V1Secret>(...)` returning the credential Secret.
  - Mock `ICustomObjectsOperations.PatchNamespacedCustomObjectAsync(...)` for the BSL apply.
  - Verify the patched body contains expected `provider`, `bucket`, `config` keys.
  - Verify `status.bslName` and `status.phase` propagate from the BSL response.

- `BackupControllerTests`:
  - Replace `EnsureReplicationSourceAsync` assertions with assertions against
    `customObjects.CreateNamespacedCustomObjectAsync` invocation:
    - kind = `Backup`, group = `velero.io`, namespace = `velero`
    - body includes `includedNamespaces`, `labelSelector`, `defaultVolumesToFsBackup`,
      `storageLocation`, `ttl`
  - Mock `customObjects.GetNamespacedCustomObjectAsync` for the velero Backup status,
    return canned JSON with `phase: Completed` / `InProgress` / `Failed`.
  - Verify condition mapping matches the table in 2.3.
  - Keep RocksDB scale-to-0 tests; verify `Deployment.Spec.Replicas = 0` before Velero
    Backup creation and `= cluster.spec.surrealdb.replicas` after `Completed`.
  - Drop tests for: per-PVC RS naming, copyMethod patch, manual trigger token races.
    These no longer apply.

- `BackupScheduleControllerTests`:
  - Verify `velero.io/Schedule` is created with our cron expression and a template body.
  - Verify mirror loop: given a list of Velero Backups, the controller creates matching
    `surrealdb.io/Backup` CRs with correct labels and owner references.
  - Keep all existing GFS keep-set tests verbatim — pure logic, no Velero coupling.
  - Add tests for `PropagateExpirationToVeleroAsync`: marking a Backup `Expired` results
    in a `DeleteBackupRequest`.

- `WebhookValidationTests`:
  - Replace `ReplicationSource` CRD probe mocks with `VeleroBackup` /
    `VeleroBackupStorageLocation` probes.
  - Add tests for the new `BackupDestination` field shape: missing `bucket`, missing
    `credentialSecretRef`, secret-not-found, secret-key-not-found.
  - Keep memory-backend rejection test verbatim.

### 5.2 Integration tests

`BackupIntegrationTests` (no real backup data movement, only controller behaviour):

- Update `CreateBackupDestination_WithMissingSecret_*` to use the new spec shape.
- Update `CreateBackupDestination_WithExistingSecret_SetsReadyTrue` to also verify a
  `VeleroBackupStorageLocation` is created in the `velero` namespace (assert via raw
  `IKubernetes` get).
- `CreateManualBackup_ForMemoryCluster_SetsPhaseToFailed` — keep, unchanged.
- `CreateBackupSchedule_CreatesBackupCr_WhenTriggered` — REWRITE: instead of asserting
  Backup CRs were created on Cronos tick, assert that a `VeleroSchedule` was created
  with the expected cron expression. Mirror-loop creation of Backup CRs is exercised in
  `BackupE2ETests` (needs real Velero ticking).
- `DeleteBackupSchedule_CascadeDeletesOwnedBackupCrs` — keep, but extend to verify the
  owned `VeleroSchedule` is also deleted (via the new finalizer).

### 5.3 New E2E test

Replace `BackupE2ETests` with `VeleroBackupE2ETests`:

```
[Test]
RocksDb_BackupCreatesVeleroBackup_AndCompletes()
  - Create BackupDestination → verify BSL Available
  - Create SurrealDbCluster (rocksdb, 1Gi PVC)
  - Wait for PVC bound
  - Create Backup CR
  - Wait for surrealdb.io/Backup.status.veleroBackupName to be set
  - Assert velero.io/Backup exists in velero ns with phase=InProgress|Completed
  - Wait for surrealdb.io/Backup.status.conditions[Complete]=True (timeout 5m)
  - Verify Deployment was scaled 0 → restored
  - Verify velero.io/Backup.status.{itemsBackedUp, totalItems} > 0

[Test]
TiKV_BackupCreatesSingleVeleroBackup_WithLabelSelector()
  - Create TiKV cluster (1 PD, 1 TiKV)
  - Wait for TiKV PVCs to exist
  - Create Backup CR
  - Assert exactly ONE velero.io/Backup is created (not N — this is the win)
  - Assert velero.io/Backup.spec.labelSelector matches pingcap.com/cluster=...
  - Wait for Complete condition

[Test]
Schedule_CreatesVeleroSchedule_AndMirrorsSpawnedBackups()
  - Create BackupSchedule with "* * * * *" cron
  - Assert velero.io/Schedule created
  - Wait one minute
  - Assert at least one velero.io/Backup spawned with label velero.io/schedule-name
  - Assert at least one surrealdb.io/Backup CR created mirroring it

[Test]
Expired_BackupTriggersDeleteBackupRequest()
  - Create a Backup, wait Complete
  - Force expiresAt to a past time, trigger reconcile
  - Assert velero.io/DeleteBackupRequest created with backupName=veleroBackupName
  - Assert velero.io/Backup eventually deleted (Velero deletes data + CR)
  - Assert surrealdb.io/Backup.status.conditions[DataVerified]=False
```

### 5.4 What to delete

- `BackupE2ETests.cs` — entire file (replaced by `VeleroBackupE2ETests.cs`)
- All test references to `ReplicationSource`, `CopyMethod`, `LastManualSync`
- VolSync prerequisite checks in test fixtures
- `BackupReconciler` standalone unit tests (if any) — class is being deleted (see Phase 2.4)

Keep:
- All non-backup tests (`SurrealDbClusterIntegrationTests`, `RocksDbBackendTests`,
  `TikvBackendTests`, `PvcIntegrationTests`, `TlsIntegrationTests`,
  `AutoGenSecretIntegrationTests`)
- GFS keep-set unit tests (pure logic, backend-agnostic)
- All webhook tests (update probe types only)

---

## 6. Decomposition Into Phases

Execution order is strict: each phase produces a committable, testable artifact. Do not
start phase N+1 until phase N's acceptance criteria are met.

### Phase 1 — Velero install + research artifacts

**Deliverables**:
1. Velero installed in `velero` namespace per §4.1 with `velero-plugin-for-aws` and
   node-agent DaemonSet.
2. Default BSL `default` reachable: `velero backup-location get` shows `Available`.
3. Smoke test: `velero backup create smoke-test --include-namespaces velero
   --default-volumes-to-fs-backup`; verify `velero backup describe smoke-test --details`
   shows `Phase: Completed` and bucket contents under `s3://myjfs/backups/smoke-test/`.
4. This document committed at `docs/research/13-velero-migration-plan.md`.
5. CLAUDE.md "Infrastructure on k0s" table updated: VolSync row marked deprecated, Velero
   row added.

**Acceptance criteria**:
- `kubectl -n velero get bsl default -o jsonpath='{.status.phase}' = "Available"`
- `velero backup create smoke-test --include-namespaces=velero --wait` completes Phase Completed
- `kubectl -n velero get pods -l deploy=velero -l name=node-agent` shows all Ready

### Phase 2 — CRD stubs + controllers rewrite

**Deliverables**:
1. New external CRD stubs: `VeleroBackup`, `VeleroSchedule`, `VeleroBackupStorageLocation`,
   `VeleroDeleteBackupRequest` under `SurrealDb.Operator.Crd/External/Velero/`.
2. `BackupDestination` spec migrated to provider/bucket/credentialSecretRef shape.
3. `Backup` and `BackupSchedule` specs amended (additive: `veleroBackupName`,
   `veleroScheduleName` status fields).
4. `BackupController`, `BackupScheduleController`, `BackupDestinationController` rewritten
   per §3.
5. Webhooks updated per §3.6.
6. `SurrealDb.Operator.Crd/External/ReplicationSource.cs` deleted.
7. `BackupReconciler` extension class deleted (logic absorbed by controllers).
8. RBAC additions (§4.4) committed as kustomize files under
   `deploy/kustomize/base/rbac/`.
9. Cross-namespace finalizers (§3.5) implemented.
10. CRD YAML regenerated via `just gen-crds`.
11. `dotnet build` clean; `just test-unit` (CRD tests + controller mocks) all pass.

**Acceptance criteria**:
- `dotnet build` succeeds with zero warnings
- `just test-unit` passes 100%
- Generated CRD YAML diff reviewed: only spec field renames, no accidental breakage to
  unrelated CRDs
- `just gen-crds` is clean (no untracked CRD files for our 4 CRDs)

### Phase 3 — Tests rewrite

**Deliverables**:
1. Unit test files (`BackupControllerTests`, `BackupScheduleControllerTests`,
   `BackupDestinationControllerTests`, `WebhookValidationTests`) updated per §5.1.
2. `BackupIntegrationTests.cs` updated per §5.2.
3. New `VeleroBackupE2ETests.cs` per §5.3 (WITHOUT real cluster yet — runs in dry-mode,
   asserting Velero CRs are constructed and submitted).
4. `BackupE2ETests.cs` deleted.
5. `samples/manifests/backup-*.yaml` updated to new BackupDestination shape.

**Acceptance criteria**:
- `just test-unit` 100% pass
- `just test-operator` (excluding new E2E that needs real Velero) 100% pass
- Manual `kubectl apply -f samples/manifests/backup-*.yaml` succeeds against a cluster
  with Velero installed (no schema validation errors)

### Phase 4 — E2E live verification

**Deliverables**:
1. Run `VeleroBackupE2ETests` against the live k0s cluster with Velero + JuiceFS:
   - RocksDB backup → Velero Backup → Completed → restore-able via `velero restore create`
   - TiKV backup → single Velero Backup → Completed
   - Schedule → Velero Schedule → spawns Backups → mirrored to surrealdb.io/Backup CRs
   - Expired → DeleteBackupRequest → data removed from BSL
2. Manual restore drill: `velero restore create --from-backup <name>` into a fresh
   namespace; verify SurrealDB pod reaches Ready and the data matches what was backed up.
3. ARCHITECTURE.md and DESIGN.md updated to reflect Velero (replace VolSync component
   diagram, update reconciliation flow, update freeze strategy table).
4. CLAUDE.md updated:
   - "Backup" lessons-learned section rewritten (drop VolSync gotchas, add Velero
     gotchas: TTL collision with our GFS, node-agent privileges, BSL provider compatibility).
   - "Infrastructure on k0s" table: drop VolSync row entirely.
5. `docs/research/04-volsync-backup.md` and `docs/research/11-juicefs-volsync-backup.md`
   prepended with `> **Status: Archived.** Superseded by [13-velero-migration-plan.md].`

**Acceptance criteria**:
- All `VeleroBackupE2ETests` green against the live cluster
- Manual restore drill succeeds (data verified intact)
- `docker run` of the operator image against the live cluster reconciles 3 sample
  BackupDestination + 1 BackupSchedule + 1 manual Backup without error logs at WARN+
- All four CRD docs render valid YAML and apply to the cluster cleanly

### Phase 5 (optional follow-up) — CSI snapshots for TiKV

Out of scope for this migration. Adds:
- Install `kubernetes-csi/external-snapshotter` controller
- Install a snapshot-capable CSI driver (TBD — likely `topolvm` or `openebs-zfs-localpv`)
- Add `velero-plugin-for-csi`
- Set `BackupDestination.spec.snapshotMoveData=true` (new field) → instructs Velero to use
  CSI snapshots + DataMover instead of FSB
- Per-cluster opt-in via `SurrealDbCluster.spec.backup.snapshotPreference=csi|fsb|auto`

Defer until JuiceFS-FSB performance is measured and proven inadequate.

---

## 7. Risk Assessment

### What could break

| Risk | Likelihood | Severity | Mitigation |
|------|------------|----------|------------|
| **Velero TTL races our GFS pass**: Velero deletes a Backup whose data we still consider Active, leaving a stale CR with `DataVerified=False`. | Medium | Low | Set Velero `ttl` to the *farthest* expiry computed by our retention windows + 7-day safety margin. Our GFS pass is the source of truth; Velero TTL is a backstop. |
| **node-agent privileges**: requires hostPath access; some hardened clusters reject this. | Low (k0s default permits) | High | Document; for hardened clusters, advise switching to CSI snapshots (Phase 5). |
| **BSL credential rotation**: rotating the user-namespace Secret doesn't auto-rotate the mirrored `velero` namespace Secret. | Medium | Medium | BackupDestinationController re-reads source Secret on every reconcile and re-applies the mirror. Add a hash annotation to detect drift. |
| **Cross-namespace owner refs don't cascade**: deleting BackupDestination leaves a dangling BSL. | High (without finalizer) | Medium | Implement the destination finalizer (§3.5). Tested in `DeleteBackupSchedule_CascadeDeletesOwnedBackupCrs`-equivalent E2E. |
| **Velero's source-generated JSON drops fields**: same KubernetesClient bug we know from VolSync `copyMethod`. | Confirmed (CLAUDE.md) | Medium | Apply every Velero CR via `customObjects.PatchNamespacedCustomObjectAsync` with explicit STJ-serialized JSON, mirroring the `PatchReplicationSourceAsync` pattern in BackupController. |
| **Webhook downtime during rollout**: the new operator binary cannot validate against the old `BackupDestination` spec. | Medium | High | Roll out in this order: (1) deploy new CRDs (additive only), (2) deploy new operator with both spec shapes accepted in webhook (transitional `OneOf` branch), (3) migrate existing CRs with a one-shot script, (4) deploy operator that rejects the legacy spec. |
| **Velero version skew**: plugin-for-aws v1.10 requires Velero 1.14+. Older Velero installs silently ignore some hook fields. | Low | Medium | Pin Velero version in `deploy/kustomize/base/velero-version.yaml` and probe `Velero` Deployment image tag in webhook startup; refuse to start if version mismatch. |
| **TiKV consistency loss**: snapshotting all TiKV PVCs simultaneously without leader-eviction may lose in-flight raft writes. | Medium | Medium | Document explicitly: this migration's TiKV path is "crash-consistent, point-in-time", same guarantee as today's per-PVC RS. Phase 5 adds proper PD leader-eviction hook. |

### Rollback strategy

A two-way rollback path exists for each phase:

- **Phase 1 (Velero install)**: `helm uninstall velero -n velero && kubectl delete ns velero`.
  Zero impact on the operator (still on VolSync).
- **Phase 2 (controller rewrite)**: revert the merge commit. CRD spec changes are
  additive *plus* required-field renames, so we MUST first run `kubectl get bd,b,bs -A
  -o yaml > pre-migration.yaml` before deploying. Restore via `kubectl apply -f
  pre-migration.yaml` after reverting.
- **Phase 3 (test rewrite)**: revert (no production impact).
- **Phase 4 (live verification)**: keep VolSync installed in parallel for 2 weeks. If
  Velero proves unstable, redeploy old operator binary; old VolSync ReplicationSources
  will be re-discovered by the legacy `BackupReconciler`. After 2 weeks, uninstall VolSync.

**Backup of backup data**: before deleting the VolSync Restic repository, take an out-of-band
`restic snapshots` listing and archive any snapshots not yet replicated to the Velero BSL.
JuiceFS bucket is the same; only the on-disk format differs (VolSync writes restic snapshots,
Velero writes Kopia repositories). Plan to keep both repos coexisting in different prefixes
of the bucket during transition (`/restic-volsync/` vs `/kopia-velero/`).

### Behavioural differences users will notice

1. **One Velero Backup per logical backup**, no more N=PVC-count fan-out for TiKV. Users
   inspecting `velero backup get` see clean, cluster-shaped backups instead of opaque
   per-volume slices.

2. **Backup data is now namespace-scoped**, not PVC-scoped. A `velero restore create
   --from-backup X` restores Deployment, Service, ConfigMap, Secret AND PVCs as a unit.
   Today's VolSync flow only restores PVC contents, leaving users to re-create the
   surrounding K8s objects manually. This is a **strict improvement** but worth calling
   out in the changelog.

3. **`status.snapshotId` semantics change**: today it holds the first ReplicationSource
   name; tomorrow it holds the Velero Backup name. Tooling that depends on the old format
   must adapt. Minor — only mentioned in design doc, not promised in any user contract.

4. **Faster small-cluster backup, slower large TiKV backup**: Kopia's deduplication kicks
   in across pods (not just within a pod), so repeated SurrealDB backups get smaller
   storage footprint. TiKV backups are now serialised across PVCs (one Velero Backup
   processes them sequentially) instead of N parallel Restic streams. For ≤3 TiKV
   replicas this is a wash; for ≥10 it's a regression. Document expected throughput.

5. **No more `surrealdb.io/backup` label on ReplicationSources**; instead all Velero CRs
   are labelled `surrealdb.io/owned-by={our-CR-name}` for traceability.

6. **BackupDestination is required to point at an S3-compatible endpoint**. The Rclone
   path is dropped. Users with non-S3 destinations (local filesystem, SFTP) must either
   front their storage with a JuiceFS or MinIO gateway, or wait for Phase 5 (CSI
   snapshots, no object store needed).

7. **`spec.expiresAt` becomes advisory** vs Velero's `ttl`. We compute `ttl = max(spec.expiresAt
   - now, longest GFS window) + 7d` and let our controller drive `Expired`. Users who set
   absurdly short `expiresAt` (< 1 minute) may see a race where Velero deletes data before
   our `Expired` condition fires. Document a minimum advisory `expiresAt = now + 5min`.

---

## 8. Open Questions

Tracked in `.omc/plans/open-questions.md`:

- [ ] Should we wrap Velero `Restore` as a new `surrealdb.io/Restore` CRD in this migration,
      or defer to a Phase 6? — Defer; restore is currently kubectl-driven (`velero restore
      create`); a typed CRD is a small but distinct workstream.
- [ ] When a user changes `BackupDestination.spec` (e.g. new bucket), should existing
      `Backup` CRs be re-pointed at the new BSL or remain pinned to the old? — Pin to old
      (immutable backup contract) but mark the BackupDestination Ready=False until either
      the user reverts or all referencing Backups are deleted.
- [ ] Do we need a `surrealdb.io/RestoreFromBackup` workflow, or is `velero restore` sufficient?
      Likely defer; surfacing it as a CRD allows owner-reference cleanup of restored
      resources but adds significant scope.
- [ ] How do we handle the case where Velero is uninstalled while we have active
      `BackupSchedule` CRs? — Webhook denies new schedules; existing schedules stay in
      `Ready=False (VeleroMissing)` until reinstall. Existing Backup CRs in `Synchronizing`
      transition to `Failed` after timeout (1h, same as today).

---

## 9. Summary Table — VolSync vs Velero Surface Map

| Concern | VolSync (today) | Velero (target) |
|---------|-----------------|------------------|
| Backup engine | Restic / Rclone (per-PVC mover Job) | Kopia (FSB via node-agent) |
| Storage model | 1 Restic repo per BackupDestination | 1 BSL per BackupDestination |
| Per-backup CRs (RocksDB) | 1 ReplicationSource | 1 Velero Backup |
| Per-backup CRs (TiKV, N replicas) | N ReplicationSources | 1 Velero Backup |
| Cron scheduling | Our `BackupScheduleController` (Cronos) | `velero.io/Schedule` (delegated) |
| Retention policy | Our GFS + Velero TTL backstop | (same — we keep GFS as source of truth) |
| Quiesce (RocksDB) | Scale Deployment to 0 (our controller) | (unchanged) Scale Deployment to 0 |
| Quiesce (TiKV) | None — best-effort cross-PVC | (unchanged) None; Phase 5 adds PD leader-eviction |
| Cross-PVC consistency | Best-effort (independent syncs) | Single Velero Backup spans all PVCs |
| Status condition surface | `Synchronizing`, `Complete`, `Failed`, `Expired`, `DataVerified` | (unchanged — same conditions, mapped from Velero phase) |
| Cleanup on delete | Owner refs (same-namespace) | Finalizers (cross-namespace) |
| External CRDs we model | `volsync.backube/ReplicationSource` | `velero.io/{Backup,Schedule,BackupStorageLocation,DeleteBackupRequest}` |
| K8s client serialization workaround | `PatchReplicationSourceAsync` for `copyMethod` | `Patch{Backup,Schedule,BSL}Async` for full spec — same pattern, broader application |
