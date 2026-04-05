# SurrealDB Operator

A Kubernetes operator for managing [SurrealDB](https://surrealdb.com) clusters, built with [KubeOps](https://github.com/dotnet/dotnet-operator-sdk) (.NET 10).

## Overview

The SurrealDB Operator manages the full lifecycle of SurrealDB clusters on Kubernetes: deployment, storage backend provisioning (TiKV or in-memory), scaling, and automated backups via VolSync.

```
┌──────────────────────────────────────────────────────────┐
│                    Kubernetes Cluster                     │
│                                                          │
│  ┌───────────────────────┐   ┌────────────────────────┐  │
│  │  SurrealDB Operator   │   │   TiDB Operator (ext)  │  │
│  │  ┌─────────────────┐  │   │   Manages TiKV/PD      │  │
│  │  │  Cluster Ctrl   │──┼───►   StatefulSets         │  │
│  │  ├─────────────────┤  │   └────────────────────────┘  │
│  │  │  Backup Ctrl    │──┼──►                            │
│  │  └─────────────────┘  │   ┌────────────────────────┐  │
│  └───────────────────────┘   │   VolSync (ext)        │  │
│                              │   ReplicationSource    │  │
│  ┌───────────┐ ┌───────────┐ └────────────────────────┘  │
│  │ SurrealDB │ │ SurrealDB │                              │
│  │ Pod       │ │ Pod       │  tikv://pd:2379             │
│  └─────┬─────┘ └─────┬─────┘                             │
│        └──────┬───────┘                                  │
│  ┌────────────▼───────────────────────┐                  │
│  │  PD StatefulSet + TiKV StatefulSet │                  │
│  └────────────────────────────────────┘                  │
└──────────────────────────────────────────────────────────┘
```

## Features

- **Declarative SurrealDB clusters** — one CR manages Deployment, Service, and ServiceAccount
- **Multiple storage backends** — `memory` (dev/test), `tikv` (production), `rocksdb` (single-node)
- **TiKV coordination** — creates and manages `TidbCluster` CRs via TiDB Operator
- **Horizontal scaling** — update `spec.surrealdb.replicas` to scale SurrealDB nodes
- **Automated backups** — VolSync `ReplicationSource` with configurable Restic retention
- **Ingress support** — optional Ingress creation with TLS
- **Health status** — Kubernetes-standard conditions (`Ready`, `TiKVReady`, `BackupHealthy`)
- **Multi-arch container** — `linux/amd64` and `linux/arm64` images published to GHCR

## Prerequisites

| Component | Version | Required? |
|-----------|---------|-----------|
| Kubernetes | 1.28+ | Yes |
| [TiDB Operator](https://docs.pingcap.com/tidb-in-kubernetes/stable/tidb-operator-overview) | 1.5+ | For `tikv` backend |
| [VolSync](https://volsync.readthedocs.io/) | 0.9+ | For backups |
| [cert-manager](https://cert-manager.io/) | 1.13+ | For webhook TLS (optional) |

## Installation

### 1. Install CRDs

```bash
kubectl apply -f https://github.com/stevefan1999-personal/surrealdb-operator/releases/latest/download/surrealdbcluster-crd.yaml
```

Or from a local clone:

```bash
kubectl apply -f deploy/crds/surrealdbcluster-crd.yaml
```

### 2. Deploy the operator

```bash
# Development (single replica, minimal resources)
kubectl apply -k deploy/kustomize/base

# Production (2 replicas, higher resource limits)
kubectl apply -k deploy/kustomize/overlays/production
```

### 3. Create a SurrealDbCluster

```bash
kubectl apply -f - <<'EOF'
apiVersion: surrealdb.io/v1alpha1
kind: SurrealDbCluster
metadata:
  name: my-cluster
  namespace: default
spec:
  surrealdb:
    replicas: 1
    image:
      repository: surrealdb/surrealdb
      tag: v3.0.5
    port: 8000
    logLevel: info
    auth:
      rootUsername: root
      rootPasswordSecretRef:
        name: surrealdb-root-password
        key: password
  storage:
    backend: memory
  service:
    type: ClusterIP
    port: 8000
EOF
```

## Usage Examples

### Production cluster with TiKV

```yaml
apiVersion: surrealdb.io/v1alpha1
kind: SurrealDbCluster
metadata:
  name: prod-cluster
  namespace: surrealdb
spec:
  surrealdb:
    replicas: 3
    image:
      repository: surrealdb/surrealdb
      tag: v3.0.5
    logLevel: warn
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

  storage:
    backend: tikv
    tikv:
      pdReplicas: 3
      tikvReplicas: 3
      pdStorage:
        storageClassName: fast-ssd
        size: 1Gi
      tikvStorage:
        storageClassName: fast-ssd
        size: 50Gi

  service:
    type: ClusterIP
    port: 8000

  backup:
    enabled: true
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
```

### Check cluster status

```bash
kubectl get surrealdbcluster my-cluster
kubectl describe surrealdbcluster my-cluster
```

## Configuration Reference

### `spec.surrealdb`

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `replicas` | integer | `1` | Number of SurrealDB pods |
| `image.repository` | string | `surrealdb/surrealdb` | Container image repository |
| `image.tag` | string | `v3.0.5` | Container image tag |
| `image.pullPolicy` | string | `IfNotPresent` | Image pull policy |
| `port` | integer | `8000` | SurrealDB listen port |
| `logLevel` | string | `info` | Log level (`none`/`error`/`warn`/`info`/`debug`/`trace`) |
| `auth.rootUsername` | string | `root` | SurrealDB root username |
| `auth.rootPasswordSecretRef` | object | — | Secret reference for root password |
| `resources` | object | — | CPU/memory requests and limits |

### `spec.storage`

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `backend` | string | `memory` | Storage backend: `memory`, `tikv`, or `rocksdb` |
| `tikv.pdReplicas` | integer | `3` | PD replicas (TiKV backend) |
| `tikv.tikvReplicas` | integer | `3` | TiKV replicas |
| `tikv.pdStorage.size` | string | `1Gi` | PD persistent volume size |
| `tikv.tikvStorage.size` | string | `10Gi` | TiKV persistent volume size |
| `persistence.enabled` | boolean | `false` | Enable PVC for rocksdb backend |
| `persistence.size` | string | `10Gi` | PVC size for rocksdb backend |

### `spec.service`

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `type` | string | `ClusterIP` | Kubernetes Service type: `ClusterIP`, `NodePort`, or `LoadBalancer` |
| `port` | integer | `8000` | Service port (forwards to SurrealDB container port) |

Use `ClusterIP` for internal access (expose via Ingress or `kubectl port-forward`).
Use `NodePort` for dev/test clusters without a load-balancer controller.
Use `LoadBalancer` on cloud clusters with a cloud load-balancer provider.

### `spec.ingress`

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `enabled` | boolean | `false` | Create an Ingress resource |
| `className` | string | — | `ingressClassName` (e.g. `nginx`, `traefik`) |
| `hosts[*].host` | string | — | Virtual hostname |
| `hosts[*].paths[*].path` | string | `/` | URL path prefix |
| `hosts[*].paths[*].pathType` | string | `Prefix` | Path match type (`Prefix` or `Exact`) |
| `tls[*].secretName` | string | — | TLS Secret name for this host group |
| `tls[*].hosts` | array | — | Hostnames covered by the TLS certificate |

The operator updates the Ingress on every reconcile to reflect spec changes.
Both Service and Ingress carry owner references and are garbage-collected when the cluster is deleted.

### `spec.backup`

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `enabled` | boolean | `false` | Enable VolSync backups |
| `schedule` | string | `0 */6 * * *` | Cron schedule for backups |
| `repositorySecretRef.name` | string | — | Restic repository config secret |
| `retain.*` | integer | — | Retention policy (hourly/daily/weekly/monthly/yearly) |
| `pruneIntervalDays` | integer | `14` | Days between prune operations |

## Development

### Prerequisites

- .NET 10 SDK
- Docker (for container publish)
- kubectl + a local Kubernetes cluster (k0s, kind, or minikube)

### Build and test

```bash
dotnet restore SurrealDb.Operator.slnx
dotnet build SurrealDb.Operator.slnx
dotnet test SurrealDb.Operator.slnx
```

### Publish container image locally

```bash
dotnet publish SurrealDb.Operator/SurrealDb.Operator.csproj \
  -c Release \
  /p:ContainerImageTag=dev
```

The container is published using `dotnet publish` with `EnableSdkContainerSupport` — no Dockerfile required.

### Run against a cluster

```bash
# Set KUBECONFIG and run the operator locally
export KUBECONFIG=~/.kube/config
dotnet run --project SurrealDb.Operator/SurrealDb.Operator.csproj
```

## Contributing

1. Fork the repository
2. Create a feature branch (`git checkout -b feat/my-feature`)
3. Make changes following the conventions in [CLAUDE.md](CLAUDE.md)
4. Run tests: `dotnet test SurrealDb.Operator.slnx`
5. Commit with conventional commits (`feat:`, `fix:`, `refactor:`, etc.)
6. Open a pull request

See [ARCHITECTURE.md](ARCHITECTURE.md) and [DESIGN.md](DESIGN.md) for architectural context.
