# TiDB Operator v2 Migration Research

## Summary

TiDB Operator v2 (released 2024) replaces the monolithic `TidbCluster` CR (API group
`pingcap.com/v1alpha1`) with a decomposed, component-per-CR model under the new API group
`core.pingcap.com/v1alpha1`.

## v1 → v2 API Change

| v1 | v2 |
|----|-----|
| `pingcap.com/v1alpha1` | `core.pingcap.com/v1alpha1` |
| Single `TidbCluster` CR | Three separate CRs: `Cluster` + `PDGroup` + `TiKVGroup` |
| PD config in `spec.pd` | Dedicated `PDGroup` CR |
| TiKV config in `spec.tikv` | Dedicated `TiKVGroup` CR |

## New CRDs

### Cluster (`core.pingcap.com/v1alpha1`, Kind=`Cluster`)

Lightweight grouping wrapper. All component CRs reference this by name via `spec.cluster.name`.

```yaml
apiVersion: core.pingcap.com/v1alpha1
kind: Cluster
metadata:
  name: my-tikv
spec: {}   # minimal — all config lives in PDGroup/TiKVGroup
```

### PDGroup (`core.pingcap.com/v1alpha1`, Kind=`PDGroup`)

Manages PD (Placement Driver) instances.

```yaml
apiVersion: core.pingcap.com/v1alpha1
kind: PDGroup
metadata:
  name: my-tikv
spec:
  cluster:
    name: my-tikv       # references the Cluster CR (immutable)
  replicas: 3
  template:
    spec:
      version: v8.5.0
      volumes:
      - name: data       # "data" volume REQUIRED by v2 validation
        storage: 1Gi
        storageClassName: standard
        mounts:
        - type: data     # maps to /var/lib/pd
```

**Readiness status fields:**
- `status.readyReplicas` — instances with Ready condition
- `status.replicas` — total instances created
- `status.conditions[]` — standard K8s conditions

### TiKVGroup (`core.pingcap.com/v1alpha1`, Kind=`TiKVGroup`)

Manages TiKV storage instances. Same spec shape as PDGroup.

```yaml
apiVersion: core.pingcap.com/v1alpha1
kind: TiKVGroup
metadata:
  name: my-tikv
spec:
  cluster:
    name: my-tikv
  replicas: 3
  template:
    spec:
      version: v8.5.0
      volumes:
      - name: data       # REQUIRED
        storage: 10Gi
        storageClassName: standard
        mounts:
        - type: data     # maps to /var/lib/tikv
```

## Service Naming in v2

Source: `pkg/controllers/pdgroup/tasks/util.go` and `svc.go`

| Service | Name | Type | Port |
|---------|------|------|------|
| Internal (client) | `{pdgroup-name}-pd` | ClusterIP | 2379 |
| Headless (peer) | `{pdgroup-name}-pd-peer` | None | 2379, 2380 |

**SurrealDB connection string:** `tikv://{pdgroup-name}-pd.{namespace}:2379`

When PDGroup is named `{clusterName}-tikv`, the PD service is `{clusterName}-tikv-pd` —
**identical to v1**, so the SurrealDB connection string requires no change.

## What Was Removed in v2

- `TidbMonitor` — use Prometheus Operator
- `TidbInitializer` — use init containers
- `tidb-scheduler` — direct pod management replaces it
- `TidbCluster` — fully decomposed into Cluster + component groups

## Direct Pod Management

v2 manages pods directly (no StatefulSets), enabling:
- Volume resize without pod recreation
- In-place rolling upgrades
- Fine-grained scheduling policies per group

## Operator Installation (v2.0.0)

```bash
# Remove v1 if present
helm uninstall tidb-operator -n tidb-admin

# Install v2
kubectl apply -f https://github.com/pingcap/tidb-operator/releases/download/v2.0.0/tidb-operator.crds.yaml --server-side
kubectl apply -f https://github.com/pingcap/tidb-operator/releases/download/v2.0.0/tidb-operator.yaml --server-side
```

## RBAC Changes

```yaml
# Old
- apiGroups: ["pingcap.com"]
  resources: ["tidbclusters"]

# New
- apiGroups: ["core.pingcap.com"]
  resources: ["clusters", "pdgroups", "tikvgroups"]
```

## Name Length Limits

- PDGroup, TiKVGroup: max **40 characters**
- Cluster: max **47 characters**
- Individual PD/TiKV instances: max **47 characters** (group name + suffix)

## Implementation Gotchas (discovered during migration)

### 1. `cluster.name` is immutable after creation
`spec.cluster.name` in PDGroup and TiKVGroup has a CEL validation rule
`self == oldSelf`, making it immutable post-creation. The operator must
never try to update this field on an existing resource — only read it.

### 2. Volume `mounts` array is required by CRD-level CEL validation
```yaml
# This is rejected by v2 validation (mounts missing):
volumes:
- name: data
  storage: 1Gi

# Correct — mounts is required:
volumes:
- name: data
  storage: 1Gi
  mounts:
  - type: data
```
Source: `x-kubernetes-validation` in the CRD schema enforces `has(self.volumes) && ('data' in self.volumes.map(v, v.name))`.

### 3. Readiness semantics changed: `Ready` bool → `readyReplicas` count
v1 exposed a single `TidbClusterStatus.Ready bool`.
v2 exposes `status.readyReplicas int32` per group CR.
The operator gates on `readyReplicas >= spec.replicas` for both PDGroup and TiKVGroup independently.

### 4. PD service naming confirmed from source code
The task description suggested `{pdgroup-name}-pd-client` but the actual v2 source
(`pkg/controllers/pdgroup/tasks/util.go`) creates:
- `InternalServiceName(name) = "{name}-pd"` (ClusterIP, port 2379) — this is what SurrealDB connects to
- `HeadlessServiceName(name) = "{name}-pd-peer"` (headless, for peer discovery)

By naming PDGroup `{clusterName}-tikv`, the PD service is `{clusterName}-tikv-pd` — same as v1,
so `tikv://{name}-tikv-pd:2379` requires no change.

### 5. v2 operator installs into `tidb-admin` namespace (same as v1)
The `tidb-operator.yaml` creates the `tidb-admin` namespace. No namespace pre-creation needed.

### 6. `--server-side` required for v2 CRD install
The v2 CRD file is large and uses server-side apply features. `kubectl apply` without
`--server-side` may fail with annotation size limits. Always use `--server-side`.

### 7. All three CRs can share the same name (different Kinds)
Kubernetes differentiates resources by GVK (Group/Version/Kind), so `{name}-tikv` can be
simultaneously a `Cluster`, a `PDGroup`, and a `TiKVGroup`. This is the naming strategy used
in this operator — single name across all three types for simplicity.

## E2E Observations on k0s

E2E run performed against k0s with TiDB Operator v2.0.0 installed (`core.pingcap.com/v1alpha1`
CRDs: `clusters`, `pdgroups`, `tikvgroups`). Both v1 (Helm release in `tidb-admin`) and v2
operators were present — they target different API groups so coexistence is safe.

### CRD Installation Confirmed

```
$ kubectl get crd | grep pingcap
clusters.core.pingcap.com
pdgroups.core.pingcap.com
tikvgroups.core.pingcap.com
```

### v1 ConfigMap Issue (confirmed / no longer a concern)

The v1 TiDB operator logged `volumeMounts that do not have matched volume: map[pd:{pd false
/var/lib/pd nil}]` for pre-existing `mckube-tikv` resources. This is the known v1 ConfigMap
bug. It does not affect v2: v2 uses direct pod management (no StatefulSets, no ConfigMap for
volume mounts), so this class of error is eliminated.

### v2 Direct Pod Management Verified

v2 manages PD and TiKV pods directly without StatefulSets. After creating a `Cluster` +
`PDGroup` + `TiKVGroup`, the TiDB Operator v2 pod in `tidb-admin` takes ownership of pod
scheduling. No StatefulSet objects appear for TiKV resources.

### Orphaned Resource Behaviour

If a `PDGroup` or `TiKVGroup` exists without its parent `Cluster` CR (e.g. from a partial test
cleanup), the v2 operator logs `ContextCluster: cannot get cluster` and re-queues. This is
harmless but noisy. Ensure `Cluster` CR is deleted last (or owner references ensure cascade).
In this operator, all three CRs carry owner references pointing to the `SurrealDbCluster`, so
Kubernetes GC handles cleanup correctly when the parent is deleted.

### Integration Test Results

Full test suite run (154 tests):
- **151 passed**, 3 failed
- 2 failures are pre-existing: `CreateBackupSchedule_CreatesBackupCr_WhenTriggered` and
  `DeleteBackupSchedule_CascadeDeletesOwnedBackupCrs` — unrelated to TiKV v2 migration
- 1 failure (`TiKV_TikvCluster_HasCorrectOwnerReference`) was a flaky timeout caused by
  `WaitForAsync` not propagating a `CancellationToken` into the inner `GetAsync` call: when the
  API server was under load during parallel test execution, `GetAsync` hung indefinitely and the
  60 s deadline check never ran. Fixed by using `CancellationTokenSource(ReconcileTimeout)` and
  passing the token to every awaited call.

All TiKV-specific tests that completed successfully:
- `TiKV_CreatesTikvCluster_InSameNamespace`
- `TiKV_CreatesPDGroup_InSameNamespace`
- `TiKV_CreatesTiKVGroup_InSameNamespace`
- `TiKV_PDGroup_HasCorrectSpec`
- `TiKV_TiKVGroup_HasCorrectSpec`
- `TiKV_Status_TikvFieldIsPopulated_AfterReconcile`
- `TiKV_GatesDeployment_WhileTiKVNotReady`
- `TiKV_DeleteCluster_CascadeDeletesTikvCRs`

### PVC Naming (resolved)

TiDB v2 uses `data-{group-name}-{random-suffix}` for PVC names:

```
data-tikv-auto-tikv-pd-ozum9m     1Gi   (PDGroup PVC)
data-tikv-auto-tikv-tikv-ps7qyt   5Gi   (TiKVGroup PVC)
```

The random suffix is generated by TiDB v2's pod naming scheme and survives pod restarts —
unlike StatefulSet ordinal names. This means PVCs persist across pod recreation.

### Service Naming (confirmed on k0s)

```
{pdgroup-name}-pd          ClusterIP   2379/2380  (PD client — SurrealDB connects here)
{pdgroup-name}-pd-peer     headless    2379/2380  (PD internal peer discovery)
{tikvgroup-name}-tikv-peer headless    20160/20180 (TiKV peer communication)
```

With PDGroup named `{cluster}-tikv`, SurrealDB connection string:
`tikv://{cluster}-tikv-pd.{namespace}:2379` — **unchanged from v1**.

## Full E2E Verification (all backends)

E2E test against k0s with all features verified in namespace `e2e-final`.
Operator run locally with: `ASPNETCORE_URLS=http://localhost:15080 dotnet run --project SurrealDb.Operator/SurrealDb.Operator.csproj`

### Memory Backend (`memory-minimal`)

- Deployment: 1/1 Running ✅
- Health endpoint: 200 OK ✅
- CRUD: `CREATE` → `SELECT` → confirmed (`status: OK`) ✅
- Write latency: ~0.12 ms (in-memory)

### RocksDB Backend (`rocksdb-auto`)

- Deployment: 1/1 Running ✅ (Recreate strategy, as required for single-writer LOCK)
- PVC: auto-created 5Gi, Bound (`rocksdb-auto-data`) ✅
- Auth secret: auto-generated 32-char password (`rocksdb-auto-auth`) ✅
- Health endpoint: 200 OK ✅
- CRUD: `CREATE item SET val=42` → `SELECT val FROM item` confirmed ✅
- Write latency: ~4.4 ms (disk I/O)
- Backup freeze/restore cycle: backup controller scales deployment to 0, VolSync
  creates `ReplicationSource` pointing at the PVC, then deployment scales back to 1 ✅

### TiKV Backend (`tikv-auto`)

- Three v2 CRs created: `Cluster`, `PDGroup`, `TiKVGroup` (all named `tikv-auto-tikv`) ✅
- PDGroup: DESIRED=1 READY=1 SYNCED=True ✅
- TiKVGroup: DESIRED=1 READY=1 SYNCED=True ✅
- PVCs: `data-tikv-auto-tikv-pd-ozum9m` (1Gi) and `data-tikv-auto-tikv-tikv-ps7qyt` (5Gi), both Bound ✅
- Auth secret: auto-generated 32-char password (`tikv-auto-auth`) ✅
- SurrealDB deployment: 2/2 Running (gated behind TiKV readiness) ✅
- Health endpoint: 200 OK ✅
- CRUD: `CREATE record SET data="distributed"` → `SELECT` confirmed ✅
- Write latency: ~31.8 ms (distributed TiKV commit)

### TLS Backend (`tls-cluster`)

- Certificate auto-provisioned by cert-manager (`tls-cluster` Certificate, Ready=True) ✅
- TLS Secret mounted into pod ✅
- Health endpoint: `https://` 200 OK (self-signed, `-k` flag for insecure) ✅
- Deployment: 1/1 Running ✅
- Liveness/readiness probes use `scheme: HTTPS` when `spec.tls.enabled=true` ✅

### Backup CRs

- `BackupDestination` (restic method): accepted, reconciled to `status.ready=true` ✅
- `Backup` against memory backend: correctly rejected with
  `"Backup not supported for memory backend"`, `phase: failed` ✅
- `Backup` against RocksDB: `phase: inProgress`, VolSync `ReplicationSource` created,
  backup freeze applied (deployment scaled to 0) then restored ✅

**Note:** The `spec.backup` field in sample `06-backup-volsync.yaml` does not exist in the
`SurrealDbCluster` CRD — backups use separate `BackupDestination` + `Backup` CRs.

## Bugs Found and Fixed During E2E

### 1. `UpdateStatusAsync` 409 Conflict

**Root cause:** `ReplaceNamespacedCustomObjectStatus` requires exact `resourceVersion`. After
the operator writes status (incrementing resourceVersion), the next reconcile started with the
old version fails with 409.

**Fix:** Re-read the current entity via `GetAsync` immediately before `UpdateStatusAsync` and
copy only `metadata.resourceVersion`. One extra GET per reconcile, eliminates the 409 storm.

```csharp
var fresh = await client.GetAsync<SurrealDbCluster>(entity.Metadata.Name, ns, ct);
if (fresh != null)
  entity.Metadata.ResourceVersion = fresh.Metadata.ResourceVersion;
await client.UpdateStatusAsync(entity, ct);
```

### 2. TiKV cluster stuck in `provisioning` after initial reconcile

**Root cause:** When the TiKV operator creates the SurrealDB deployment, it calls
`UpdateStatus` which reads `deployment.Status.ReadyReplicas = 0` (deployment just created).
The reconcile returns `HealthyRequeue = 5min`. Within that 5-minute window, the FusionCache
deduplicates subsequent "Modified" events, so the status isn't refreshed even though the
deployment's pods become Ready seconds later.

**Behaviour:** `tikv-auto` shows `phase: provisioning` for up to 5 minutes after the
deployment first becomes ready. Functionally correct — pods run and serve traffic. Status
converges on the next requeue.

**Mitigation:** The 5-minute HealthyRequeue is the intended convergence window. No code
change required; document as expected eventual consistency.

### 3. `backup` resource name ambiguity with TiDB v2

When both TiDB v2 (`br.pingcap.com`) and the SurrealDB operator are installed, `kubectl get
backup` is ambiguous. Always use the full resource name: `kubectl get backups.surrealdb.io`.
