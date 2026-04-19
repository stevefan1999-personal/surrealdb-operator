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
├── spec.provider        → S3-compatible endpoint config (bucket, endpoint, region, prefix)
├── spec.credentialSecretRef → AWS-style credentials secret
└── status.ready         → BSL existence + availability validated by controller
                           owns: BackupStorageLocation in velero ns (tracked via labels)

Backup (namespaced)
├── spec.clusterRef      → SurrealDbCluster being backed up
├── spec.destinationRef  → BackupDestination / BSL target
└── status.conditions    → Synchronizing, Complete, Failed, Expired, DataVerified
                           owns: velero.io/Backup in velero ns (tracked via labels)

BackupSchedule (namespaced)
├── spec.clusterRef      → SurrealDbCluster being backed up
├── spec.destinationRef  → BackupDestination / BSL target
├── spec.schedule        → Cron expression forwarded to Velero Schedule CR
├── spec.retain          → GFS retention windows (last/hourly/daily/weekly/monthly/yearly)
└── owns: velero.io/Schedule in velero ns + mirrors spawned Backup CRs

Restore (namespaced)
├── spec.backupRef       → surrealdb.io/Backup to restore from
├── spec.targetClusterRef→ optional SurrealDbCluster to restore into
├── spec.namespaceMapping→ optional namespace remapping
├── spec.restorePVs      → whether to restore PersistentVolumes (default: true)
└── status.conditions    → Restoring, Complete, Failed
                           owns: velero.io/Restore in velero ns (tracked via labels)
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

> **Note:** Backup/restore lifecycle is handled by four independent controllers
> (`BackupDestinationController`, `BackupController`, `BackupScheduleController`,
> `RestoreController`) rather than inline in the cluster reconciler.
> See [DESIGN.md](DESIGN.md) for the backup system design.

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

## Backup Architecture

Backups and restores are delegated entirely to Velero v1.18. The operator's role is to translate
intent expressed in `surrealdb.io` CRs into `velero.io` CRs, and to mirror Velero status back
into our conditions model.

### Controller Responsibilities

| Controller | Creates in velero ns | Watches | Mirrors back |
|---|---|---|---|
| `BackupDestinationController` | `BackupStorageLocation` | BSL `.status.phase` | `status.ready` on BackupDestination |
| `BackupController` | `velero.io/Backup` | Backup `.status.phase` | Synchronizing/Complete/Failed conditions on surrealdb.io/Backup |
| `BackupScheduleController` | `velero.io/Schedule` | Schedule-spawned Backup CRs | Creates `surrealdb.io/Backup` mirrors; GFS retention/GC pipeline applies |
| `RestoreController` | `velero.io/Restore` | Restore `.status.phase` | Restoring/Complete/Failed conditions on surrealdb.io/Restore |

### Cross-Namespace Ownership

Kubernetes forbids owner references across namespaces. Velero CRs live in the `velero` namespace
while our CRs live in the user's namespace. The operator tracks ownership via labels:

- `surrealdb.io/backup-name` — name of the owning `surrealdb.io/Backup`
- `surrealdb.io/namespace` — namespace of the owning CR

Velero CRs are garbage-collected by the operator's `DeletedAsync` handler (which calls
`DeleteBackupRequest` for Backups, or deletes the Restore/Schedule CR directly).

### Velero Backup Phase → Our Conditions

| Velero phase | surrealdb.io condition |
|---|---|
| New, Queued, InProgress, WaitingForPluginOperations | Synchronizing=True |
| Completed | Complete=True, Synchronizing=False |
| Failed, PartiallyFailed, FailedValidation | Failed=True |

### Why No Freeze (RocksDB)

The previous VolSync approach scaled the SurrealDB Deployment to 0 before snapshotting the PVC
to guarantee write-quiescence. Velero File System Backup (Kopia) requires the **pod to be running
and the PVC mounted** — `node-agent` reads files directly from the pod's volume mount. A scaled-to-0
pod means no `PodVolumeBackup` is created; Velero silently completes the backup with 0 bytes.
Crash-consistent backups are therefore accepted for now. Pre/post exec hooks are a future option
for application-level quiescence without stopping the pod.

### Storage Path

```
BackupDestination (surrealdb ns)
  └── BackupStorageLocation (velero ns)
        └── JuiceFS S3 gateway (juicefs ns, :9000)
              └── bucket: myjfs / prefix: surrealdb/
                    └── kopia repository per namespace+BSL
                          └── PodVolumeBackup snapshots
```

## Project Structure

```
SurrealDb.Operator.slnx          # Solution (new slnx format)
Directory.Build.props             # Shared build properties
Directory.Packages.props          # Central package management
SurrealDb.Operator.Crd/          # CRD entity definitions (class library)
  External/                      #   Stub types for TikvCluster/TikvPDGroup/TikvTiKVGroup (TiDB Operator v2),
                                 #   VeleroBackup/VeleroRestore/VeleroSchedule/VeleroDeleteBackupRequest/
                                 #   BackupStorageLocation (Velero), Certificate (cert-manager)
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
| Velero v1.18 + velero-plugin-for-aws v1.14 | PVC backup via File System Backup (Kopia uploader); node-agent DaemonSet required | Optional (for backup/restore feature) |
| csi-driver-host-path | CSI driver required for Velero FSB on k0s (hostPath PVs are not supported by Velero FSB) | Optional (required on k0s for backup) |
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
types. Properties added to external CRD stubs (Velero CRs, Certificate, etc.) are silently omitted
during JSON serialization. The operator works around this by applying JSON merge patches via
`IKubernetes.CustomObjects.PatchNamespacedCustomObjectAsync` after resource creation. This applies
to all Velero CRs created by the backup/restore controllers.

### Velero FSB requires a running pod and a CSI-backed StorageClass
Velero File System Backup (Kopia uploader via node-agent) requires the target pod to be running
with the PVC mounted at backup time. `hostPath` PVs (created by rancher's `local-path`
StorageClass) are not supported — Velero silently skips the `PodVolumeBackup`. On k0s, install
`csi-driver-host-path` and use its StorageClass for SurrealDB PVCs. The SurrealDB pod also
requires `runAsUser: 0` / `fsGroup: 0` (or a matching fsGroup) for the csi-hostpath PV to be
accessible.

### k0s kubelet path requires node-agent patching
The node-agent DaemonSet and `csi-driver-host-path` expect kubelet state at `/var/lib/kubelet/...`.
On k0s the path is `/var/lib/k0s/kubelet/...`. The `just velero-install` recipe patches both
DaemonSets automatically after install.

## Design Decisions

See [DESIGN.md](DESIGN.md) for detailed design decisions and trade-offs.
See [docs/research/](docs/research/) for research findings informing these decisions.
