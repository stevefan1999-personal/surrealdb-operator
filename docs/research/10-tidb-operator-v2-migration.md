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
