# Architecture

## Overview

The SurrealDB Operator is a Kubernetes operator built with [KubeOps](https://github.com/dotnet/dotnet-operator-sdk) (.NET) that manages the full lifecycle of SurrealDB clusters on Kubernetes. It coordinates SurrealDB deployment, TiKV storage backend provisioning, scaling, automated backups via Velero, and point-in-time restores.

## Component Diagram

```
┌──────────────────────────────────────────────────────────────────────┐
│                        Kubernetes Cluster                             │
│                                                                      │
│  ┌──────────────────────────────────┐                                │
│  │       SurrealDB Operator         │                                │
│  │  ┌─────────────────────────────┐ │  ┌──────────────────────────┐ │
│  │  │ SurrealDbClusterController  │─┼──► TiDB Operator v2         │ │
│  │  │  • TikvReconciler (static)  │ │  │ Cluster/PDGroup/TiKVGroup│ │
│  │  │  • TlsReconciler (static)   │ │  └──────────────────────────┘ │
│  │  └─────────────────────────────┘ │                                │
│  │  ┌─────────────────────────────┐ │  ┌──────────────────────────┐ │
│  │  │ BackupDestinationController │─┼──► velero ns:               │ │
│  │  │ BackupController            │ │  │  BackupStorageLocation   │ │
│  │  │ BackupScheduleController    │─┼──►  Backup / Schedule CRs   │ │
│  │  │ RestoreController           │─┼──►  Restore CRs             │ │
│  │  └─────────────────────────────┘ │  └──────────────────────────┘ │
│  │  ┌─────────────────────────────┐ │                                │
│  │  │  Admission Webhooks (HTTPS) │◄├── Kubernetes API server        │
│  │  │  SurrealDbClusterValidation │ │   (ValidatingWebhook)          │
│  │  │  BackupValidation           │ │                                │
│  │  │  BackupScheduleValidation   │ │                                │
│  │  │  BackupDestinationValidation│ │                                │
│  │  └─────────────────────────────┘ │                                │
│  └──────────────────────────────────┘                                │
│                                                                      │
│  ┌──────────────┐  ┌──────────────┐  ┌──────────────────────────┐   │
│  │ SurrealDB    │  │ SurrealDB    │  │ BackupDestination         │   │
│  │ Pod (n=1..N) │  │ Pod          │  │ Backup / BackupSchedule  │   │
│  └──────┬───────┘  └──────┬───────┘  │ Restore CRs              │   │
│         └──────────────────┤         └──────────────────────────┘   │
│                     tikv://pd:2379                                   │
│  ┌──────────────┐  ┌──────┴───────┐  ┌──────────────┐               │
│  │ PD           │  │ TiKV         │  │ TiKV         │               │
│  │ StatefulSet  │  │ StatefulSet  │  │ StatefulSet  │               │
│  │ (n=1..N)     │  │ (n=1..N)     │  │              │               │
│  └──────────────┘  └──────────────┘  └──────────────┘               │
│                                                                      │
│  ┌──────────────────────────────────────────────────────────────┐   │
│  │ velero namespace                                              │   │
│  │  velero Deployment + node-agent DaemonSet (Kopia FSB)        │   │
│  │  BackupStorageLocation → JuiceFS S3 (juicefs-s3-gateway:9000)│   │
│  └──────────────────────────────────────────────────────────────┘   │
└──────────────────────────────────────────────────────────────────────┘
```

> **Note:** `SurrealDbClusterController` is the primary controller. `TikvReconciler` and
> `TlsReconciler` are static helpers it calls inline. The four backup/restore controllers
> (`BackupDestinationController`, `BackupController`, `BackupScheduleController`,
> `RestoreController`) are independent KubeOps controller registrations with their own
> reconcile loops. All Velero CRs are created in the `velero` namespace; cross-namespace
> ownership is tracked via labels rather than owner references.
> The four admission webhooks intercept resource creation/update before it reaches
> the controllers, failing fast when required dependencies are absent.

## Admission Webhooks

The operator exposes four `ValidatingAdmissionWebhook` endpoints. The Kubernetes API
server calls them synchronously before admitting a resource — a `Deny` response causes
the `kubectl apply` to fail with a human-readable message.

| Webhook | Resources | What triggers a deny |
|---------|-----------|----------------------|
| `SurrealDbClusterValidationWebhook` | Create, Update | `storage.backend: tikv` without TiDB Operator v2 installed; `tls.issuerRef` set without cert-manager installed |
| `BackupValidationWebhook` | Create | Velero not installed; named `BackupDestination` missing or `status.ready=false`; cluster missing; `storage.backend: memory` |
| `BackupScheduleValidationWebhook` | Create | Same checks as Backup (except memory-backend restriction) |
| `BackupDestinationValidationWebhook` | Create, Update | `credentialSecretRef` Secret not found in namespace; `bucket` or `endpoint` empty |

### User-facing error examples

```
# Trying to create a TiKV cluster without TiDB Operator v2:
Error from server: admission webhook "surrealdbcluster.surrealdb.io" denied the request:
  TiDB Operator v2 is not installed. Install tidb-operator v2 before using storage.backend=tikv.

# Trying to create a Backup when Velero is absent:
Error from server: admission webhook "backup.surrealdb.io" denied the request:
  Velero is not installed. Deploy Velero to enable backups.

# Trying to create a BackupDestination with a missing secret:
Error from server: admission webhook "backupdestination.surrealdb.io" denied the request:
  Secret 'my-repo-secret' not found.
```

### Webhook TLS

The Kubernetes API server requires HTTPS to call admission webhooks. KubeOps generates
a self-signed TLS certificate for the webhook server automatically and injects the
`caBundle` into the `ValidatingWebhookConfiguration`. No cert-manager is required for
the webhook TLS itself — cert-manager is only needed when `spec.tls.issuerRef` is set on
a `SurrealDbCluster`.

## CRD Hierarchy

Inspired by TiDB Operator's three-tier design:

```
SurrealDbCluster (root CR)
├── spec.surrealdb.*     → SurrealDB Deployment + Service
├── spec.tikv.*          → Cluster + PDGroup + TiKVGroup CRs (managed by TiDB Operator v2)
└── status               → Aggregate health of all components

BackupDestination (namespaced)
└── status.ready         → Secret existence validated by controller

Backup (namespaced)
├── spec.clusterRef      → SurrealDbCluster being backed up
├── spec.destinationRef  → BackupDestination repository target
└── status.conditions    → Synchronizing, Complete, Failed, Expired, DataVerified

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
│ 1. AuthSecret         │──► If rootPasswordSecretRef absent: create
│                       │    "{cluster}-auth" Secret with random 32-char
│                       │    password (idempotent — skipped if exists)
│ 2. ServiceAccount     │──► Create SA (idempotent, no update)
│ 3. [if tikv backend]  │
│    TikvReconciler     │──► Create/update Cluster + PDGroup + TiKVGroup CRs
│    ← not ready?       │    Return early, requeue 30s
│ 4. [if rocksdb]       │
│    PVC                │──► Auto-create "{cluster}-data" PVC
│                       │    (skip if existingClaimName set)
│ 5. ConfigMap          │──► Create/update config data
│ 6. Deployment         │──► Create/update (replicas, image, args)
│ 7. Service            │──► Create (idempotent, no update)
│ 8. [if ingress.enabled│
│    Ingress            │──► Create/update ingress rules
│ 9. UpdateStatus       │──► Write conditions (Ready, Progressing, Degraded, SurrealDBHealthy) + TiKV status (clusterId, pdEndpoint, clusterConditions) + auth secret
│                       │    name to CR
│10. Requeue 5min       │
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
  External/                      #   Stub types for TikvCluster/TikvPDGroup/TikvTiKVGroup (TiDB Operator v2), ReplicationSource CRDs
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
  juicefs-s3-gateway.yaml        #   JuiceFS S3 gateway deployment manifest
generated/                       # Source-generated files (KubeOps generators, gitignored)
docs/                            # Research, architecture, design docs
  research/                      #   01..06 research docs
.github/workflows/               # CI/CD (GitHub Actions)
```

## External Dependencies

| Component | Role | Required? |
|-----------|------|-----------|
| SurrealDB v3.0.5 | Database engine managed by this operator | Yes |
| TiDB Operator v2 | Manages TiKV/PD lifecycle via Cluster/PDGroup/TiKVGroup CRs (core.pingcap.com/v1alpha1) | Yes (for tikv backend) |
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

### KubernetesClient drops properties on external CRD stubs
The `k8s.io` C# client uses a source-generated `JsonTypeInfoResolver` that only knows built-in V1*
types. Properties added to external CRD stubs (like `ResticSpec.CopyMethod`) are silently omitted
during JSON serialization. The operator works around this by applying JSON merge patches via
`IKubernetes.CustomObjects.PatchNamespacedCustomObjectAsync` after resource creation.

## Design Decisions

See [DESIGN.md](DESIGN.md) for detailed design decisions and trade-offs.
See [docs/research/](docs/research/) for research findings informing these decisions.
