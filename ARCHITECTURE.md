# Architecture

## Overview

The SurrealDB Operator is a Kubernetes operator built with [KubeOps](https://github.com/dotnet/dotnet-operator-sdk) (.NET) that manages the full lifecycle of SurrealDB clusters on Kubernetes. It coordinates SurrealDB deployment, TiKV storage backend provisioning, scaling, and automated backups via VolSync.

## Component Diagram

```
┌──────────────────────────────────────────────────────────────┐
│                      Kubernetes Cluster                       │
│                                                              │
│  ┌──────────────────────────────────┐                        │
│  │       SurrealDB Operator         │                        │
│  │  ┌─────────────────────────────┐ │  ┌──────────────────┐ │
│  │  │ SurrealDbClusterController  │─┼──► TiDB Operator    │ │
│  │  │  • TikvReconciler (static)  │ │  │ TidbCluster CRs  │ │
│  │  │  • TlsReconciler (static)   │ │  └──────────────────┘ │
│  │  └─────────────────────────────┘ │                        │
│  │  ┌─────────────────────────────┐ │  ┌──────────────────┐ │
│  │  │ BackupDestinationController │ │  │ VolSync (ext)    │ │
│  │  │ BackupController            │─┼──► ReplicationSource│ │
│  │  │ BackupScheduleController    │ │  └──────────────────┘ │
│  │  └─────────────────────────────┘ │                        │
│  └──────────────────────────────────┘                        │
│                                                              │
│  ┌──────────────┐  ┌──────────────┐  ┌──────────────────┐   │
│  │ SurrealDB    │  │ SurrealDB    │  │ BackupDestination │   │
│  │ Pod (n=1..N) │  │ Pod          │  │ Backup CRs       │   │
│  └──────┬───────┘  └──────┬───────┘  │ BackupSchedule   │   │
│         └──────────────────┤         └──────────────────┘   │
│                     tikv://pd:2379                           │
│  ┌──────────────┐  ┌──────┴───────┐  ┌──────────────┐       │
│  │ PD           │  │ TiKV         │  │ TiKV         │       │
│  │ StatefulSet  │  │ StatefulSet  │  │ StatefulSet  │       │
│  │ (n=1..N)     │  │ (n=1..N)     │  │              │       │
│  └──────────────┘  └──────────────┘  └──────────────┘       │
└──────────────────────────────────────────────────────────────┘
```

> **Note:** `SurrealDbClusterController` is the primary controller. `TikvReconciler` and
> `TlsReconciler` are static helpers it calls inline. The three backup controllers
> (`BackupDestinationController`, `BackupController`, `BackupScheduleController`) are
> independent KubeOps controller registrations with their own reconcile loops.

## CRD Hierarchy

Inspired by TiDB Operator's three-tier design:

```
SurrealDbCluster (root CR)
├── spec.surrealdb.*     → SurrealDB Deployment + Service
├── spec.tikv.*          → TidbCluster CR (managed by TiDB Operator)
└── status               → Aggregate health of all components

BackupDestination (namespaced)
└── status.ready         → Secret existence validated by controller

Backup (namespaced)
├── spec.clusterRef      → SurrealDbCluster being backed up
├── spec.destinationRef  → BackupDestination repository target
└── status.phase         → Waiting→InProgress→Active→Expired|Failed|NonExistent

BackupSchedule (namespaced)
├── spec.clusterRef      → SurrealDbCluster being backed up
├── spec.destinationRef  → BackupDestination repository target
├── spec.schedule        → Cron expression (Cronos library)
├── spec.retain          → GFS retention windows (last/hourly/daily/weekly/monthly/yearly)
└── owns: Backup CRs     → Auto-created with owner reference (cascade delete)
```

## Reconciliation Flow

```
SurrealDbCluster CR created/updated
        │
        ▼
┌───────────────────────┐
│ SurrealDbClusterCtrl  │
│                       │
│ 1. ServiceAccount     │──► Create SA (idempotent, no update)
│ 2. [if tikv backend]  │
│    TikvReconciler     │──► Create/update TidbCluster CR
│    ← not ready?       │    Return early, requeue 30s
│ 3. ConfigMap          │──► Create/update config data
│ 4. Deployment         │──► Create/update (replicas, image, args)
│ 5. Service            │──► Create (idempotent, no update)
│ 6. [if ingress.enabled│
│    Ingress            │──► Create/update ingress rules
│ 7. UpdateStatus       │──► Write phase + conditions to CR
│ 8. Requeue 5min       │
└───────────────────────┘
```

> **Note:** Backup lifecycle is now handled by three independent controllers
> (`BackupDestinationController`, `BackupController`, `BackupScheduleController`) rather than
> inline in the cluster reconciler. See [DESIGN.md](DESIGN.md) for the backup system design.

## Networking

The operator always creates a Kubernetes `Service` for every `SurrealDbCluster`. An optional `Ingress`
is created when `spec.ingress.enabled = true`.

| Resource | When created | Default type |
|----------|--------------|--------------|
| Service  | Always       | `ClusterIP` (overridable via `spec.surrealdb.serviceType`) |
| Ingress  | `spec.ingress.enabled = true` | Depends on IngressClass |

Both resources carry owner references pointing at the parent `SurrealDbCluster`, so they are
garbage-collected automatically when the CR is deleted (Kubernetes cascading deletion).

For local development access from outside the cluster, use `kubectl port-forward`:

```bash
kubectl port-forward svc/<cluster-name>-surrealdb 8000
```

## Project Structure

```
SurrealDb.Operator.slnx          # Solution (new slnx format)
Directory.Build.props             # Shared build properties
Directory.Packages.props          # Central package management
SurrealDb.Operator.Crd/          # CRD entity definitions (class library)
  External/                      #   Stub types for TidbCluster, ReplicationSource CRDs
SurrealDb.Operator/              # Operator binary (controllers, reconcilers)
  Controllers/                   #   SurrealDbClusterController
  Extensions/                    #   KubernetesExtensions, TikvReconciler, BackupReconciler
SurrealDb.Operator.Tests/        # Unit + integration tests
  Integration/                   #   K0sOperatorFixture + integration test classes
SurrealDb.Operator.Crd.Tests/    # CRD default/validation tests
samples/                         # Demo applications using the SurrealDB .NET SDK
  SurrealDb.Demo.Console/        #   Console app: basic CRUD, live queries
  SurrealDb.Demo.WebApi/         #   ASP.NET Core Web API: Todo CRUD with Swagger
surrealdb.net/                   # Local checkout of SurrealDB .NET SDK (ProjectReference)
deploy/                          # Kubernetes manifests (kustomize)
  crds/                          #   surrealdbcluster-crd.yaml
  kustomize/base/                #   Base operator deployment
  kustomize/overlays/            #   production, local overlays
docs/                            # Research, architecture, design docs
  research/                      #   01..06 research docs
.github/workflows/               # CI/CD (GitHub Actions)
```

## External Dependencies

| Component | Role | Required? |
|-----------|------|-----------|
| SurrealDB v3.0.5 | Database engine managed by this operator | Yes |
| TiDB Operator | Manages TiKV/PD lifecycle | Yes (for tikv backend) |
| VolSync | PVC backup via Restic | Optional (for backup feature) |
| cert-manager v1 | Automated TLS certificate provisioning for SurrealDB pods and Ingress | Optional (for `spec.tls.enabled`) |

## Known Issues

### Status update 409 conflict on first reconcile
On the very first reconcile of a new `SurrealDbCluster`, `UpdateStatusAsync` can return HTTP 409
(Conflict) because the resource version changes between create and the first reconcile loop.
KubeOps requeues automatically on conflict, so this resolves itself on the next reconcile.
The reconcile log will show a warning like `"Conflict updating status"` — this is expected and not
a bug in the controller logic.

### Proxy bypass required for .NET HTTP client
.NET's `HttpClient` does not support CIDR-notation `NO_PROXY` entries (e.g. `10.0.0.0/8`).
The k0s API server IP must be listed explicitly in `NO_PROXY` for the operator to reach the
cluster API when a proxy is configured. `K0sOperatorFixture.EnsureProxyBypass()` handles this
automatically for integration tests by parsing the `kubectl config` cluster URL.

### SurrealDB v3 requires explicit namespace and database definition
SurrealDB v3 no longer auto-creates namespaces or databases on first use. Any client (operator
reconciler or SDK consumer) must issue `DEFINE NAMESPACE IF NOT EXISTS` and
`DEFINE DATABASE IF NOT EXISTS` before executing queries. The `.NET SDK` `Use(ns, db)` call only
selects the namespace/database context — it does not create them. The integration tests handle this
via an explicit setup step in the fixture before any data queries are made.

## Design Decisions

See [DESIGN.md](DESIGN.md) for detailed design decisions and trade-offs.
See [docs/research/](docs/research/) for research findings informing these decisions.
