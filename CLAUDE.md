# SurrealDB Operator

## Project Overview
A Kubernetes operator for managing SurrealDB clusters, built with KubeOps (.NET 10).
Manages SurrealDB deployment, TiKV storage backend (via TiDB Operator v2), TLS (via cert-manager),
automated backups (via Velero v1.18), and auto-generated auth secrets.

## Tech Stack
- **.NET 10.0** with KubeOps 10.3.2 + KubeOps.Operator.Web (webhooks)
- **Solution format**: slnx (new XML-based)
- **Package management**: Central Package Management via Directory.Packages.props
- **Container publishing**: `dotnet publish` with EnableSdkContainerSupport (no Dockerfile)
- **Testing**: TUnit 1.0.0 + NSubstitute
- **Code quality**: SonarQube + dotnet-sonarscanner + .editorconfig
- **SurrealDB SDK**: SurrealDb.Net NuGet package (v3 compatible)
- **Backup engine**: Velero v1.18.0 + velero-plugin-for-aws v1.14.0 + node-agent (Kopia FSB uploader)

## Project Structure
```
SurrealDb.Operator.Crd/       → CRD entity definitions
  External/                   →   TikvCluster, TikvPDGroup, TikvTiKVGroup (TiDB v2)
                              →   VeleroBackup, VeleroRestore, VeleroSchedule,
                                  VeleroDeleteBackupRequest, BackupStorageLocation (Velero)
                              →   Certificate (cert-manager)
SurrealDb.Operator/           → Operator binary
  Controllers/                →   SurrealDbCluster, Backup, BackupDestination, BackupSchedule, Restore
  Extensions/                 →   TikvReconciler, TlsReconciler, BackupReconciler, KubernetesExtensions
  Webhooks/                   →   Validation webhooks for all CRDs
  Finalizers/                 →   SurrealDbClusterFinalizer
SurrealDb.Operator.Tests/     → Unit + integration tests
  Integration/                →   K0sOperatorFixture, per-backend test classes
SurrealDb.Operator.Crd.Tests/ → CRD default/validation tests
samples/                      → Demo apps (Console CRUD, Web API) + deploy manifests + examples
deploy/                       → Kustomize manifests (base/production/local) + CRDs
  juicefs-s3-gateway.yaml     →   JuiceFS S3 gateway deployment manifest
generated/                    → Source-generated files (KubeOps generators, gitignored)
docs/                         → Research (13 docs), architecture, design
```

## Quick Reference (Justfile)
```bash
just                    # list all recipes
just build              # dotnet build
just lint               # dotnet format/analyzer lint checks
just test               # all tests (unit + integration + e2e)
just test-unit          # all unit tests (no cluster)
just test-integration   # integration tests (needs k0s/k3s)
just test-e2e           # backup/restore e2e tests (needs k0s/k3s + Velero)
just run                # run operator locally against k0s
just gen-crds           # regenerate CRD YAML from code (filters external stubs)
just publish <tag>      # build + push container image
just publish-all <tag>  # operator + both demo apps
just deploy-crds        # apply CRDs to cluster
just deploy             # deploy operator via kustomize
just deploy-samples     # deploy sample apps + SurrealDbCluster CR
just demo               # run console demo app
just sonar              # full SonarQube analysis
just clean              # clean build artifacts
just velero-install     # install Velero v1.18 + aws plugin + node-agent (k0s paths patched)
just velero-uninstall   # uninstall Velero from the cluster
```

## CRDs Managed by This Operator
| CRD | Group | Purpose |
|-----|-------|---------|
| SurrealDbCluster | surrealdb.io | Root CR for a SurrealDB deployment |
| BackupDestination | surrealdb.io | WHERE: S3-compatible backup target (Velero BSL config) |
| Backup | surrealdb.io | WHAT: single backup with lifecycle |
| BackupSchedule | surrealdb.io | WHEN: cron schedule + retention + GC |
| Restore | surrealdb.io | HOW: restore from a named Backup into a cluster |

## External CRD Stubs (not managed, just referenced)
| Stub | Group | Owner |
|------|-------|-------|
| TikvCluster (Cluster) | core.pingcap.com | TiDB Operator v2 |
| TikvPDGroup (PDGroup) | core.pingcap.com | TiDB Operator v2 |
| TikvTiKVGroup (TiKVGroup) | core.pingcap.com | TiDB Operator v2 |
| VeleroBackup (Backup) | velero.io | Velero |
| VeleroRestore (Restore) | velero.io | Velero |
| VeleroSchedule (Schedule) | velero.io | Velero |
| VeleroDeleteBackupRequest (DeleteBackupRequest) | velero.io | Velero |
| BackupStorageLocation | velero.io | Velero |
| Certificate | cert-manager.io | cert-manager |

## Conventions
- CRDs: `[KubernetesEntity]` with group `surrealdb.io`, apiVersion `v1alpha1`
- **`[KubernetesEntity]` lives in `k8s.Models`** — every entity file needs `using k8s.Models;`
- External stubs: self-initializing constructors set `ApiVersion`/`Kind` (KubeOps generators don't cover them)
- Controllers: `IEntityController<T>` with `ReconcileAsync`/`DeletedAsync`
- Owner references on ALL managed resources (cascade delete)
- Enums: camelCase `[JsonStringEnumMemberName("camelCase")]` for user-facing spec fields (StorageBackend, BackupMethod, RetentionPolicy); PascalCase for operator-set status conditions
- Status: conditions-only (no Phase enum) — use `V1Condition` with Type/Status/Reason/Message/LastTransitionTime
- 2-space indentation, functional style, no dead code
- Commit each discrete unit of work individually

## Lessons Learned & Caveats

### KubeOps
- `IAsyncInitializer` (TUnit) conflicts with KubeOps `PropertyInjectionSourceGenerator` — use `[Before(Class)]`/`[After(Class)]` or `IDisposable` instead
- Status update 409 Conflict on first reconcile is normal — KubeOps retries automatically
- `SelfContained=true` in operator csproj blocks test project references — gate it behind `$(IsPublishing)`
- CRD generation: `dotnet kubeops generate op` (not `generate crds`) — generates ALL entities including external stubs, so filter with `just gen-crds`
- KubeOps source generator emits to `./generated/{Project}/{TFM}/` — set `CompilerGeneratedFilesOutputPath` in Directory.Build.props
- `IKubernetes` (raw k8s client) is auto-registered by `AddKubernetesOperator()` — inject directly for operations KubeOps client doesn't support

### .NET on Kubernetes
- `NO_PROXY` doesn't support CIDR notation in .NET — add explicit IPs (fixture does this via `EnsureProxyBypass()`)
- `TestingPlatformDotnetTestSupport=true` required for `dotnet test` on .NET 10 (TUnit uses Microsoft.Testing.Platform)
- `dotnet run --project` works better than `dotnet test` for TUnit
- ASP.NET default port 5000 may conflict — set `ASPNETCORE_URLS` when running locally

### SurrealDB v3
- Requires explicit `DEFINE NAMESPACE IF NOT EXISTS` / `DEFINE DATABASE IF NOT EXISTS` before use
- Auth: `SURREAL_USER`/`SURREAL_PASS` env vars OR `--user`/`--pass` CLI args
- Without auth config, operator auto-generates `{cluster}-auth` Secret (CNPG pattern)
- SDK: use SurrealDb.Net 0.10.2+ from NuGet for SurrealDB v3 compatibility

### TiDB Operator v2
- API group changed: `core.pingcap.com/v1alpha1` (was `pingcap.com/v1alpha1`)
- Monolithic `TidbCluster` → decomposed `Cluster` + `PDGroup` + `TiKVGroup`
- Install: `kubectl apply --server-side` from GitHub releases (not Helm)
- `cluster.name` is immutable post-creation (CEL validation)
- `volumes[].mounts` is required (not optional) in PDGroup/TiKVGroup spec
- Readiness: `status.readyReplicas` (int32), no `Ready` bool
- PD service name: `{pdgroup-name}-pd:2379`
- **Must remove v1 CRDs** (`pingcap.com`) after installing v2 — v2 creates legacy `TidbCluster` (v1) resources that spawn StatefulSets expecting ConfigMaps the v2 operator doesn't create, causing stuck PD pods

### RocksDB
- Single-writer LOCK file — use `Recreate` update strategy (not `RollingUpdate`)
- Operator auto-creates `{cluster}-data` PVC, or user provides `existingClaimName`

### TLS (cert-manager)
- Probe scheme must be `HTTPS` when TLS enabled (not `HTTP`) — otherwise kubelet gets TLS alert and pod crash-loops
- Two modes: managed (issuerRef → Certificate CR) or BYO (secretName only)

### Backup
- BackupDestination validates credential secrets exist at admission time (webhook)
- Memory backend cannot be backed up — webhook denies it
- Status updates: always re-fetch entity before `UpdateStatusAsync` to prevent 409 Conflict (use `CommitStatusAsync` pattern)
- Conditions-only model: Backup lifecycle uses conditions (Synchronizing, Complete, Failed, Expired, DataVerified) instead of Phase enum
- Active backups are periodically verified: DataVerified condition checks if owned VeleroBackup CRs still exist in the velero namespace

### Velero
- **FSB needs a running pod**: Velero File System Backup (Kopia uploader) requires the pod to be running with the PVC mounted — the old "scale to 0 for RocksDB consistency" strategy is incompatible and has been dropped. Pod must be RUNNING for `PodVolumeBackup` to be created; if the pod is absent, FSB is silently skipped.
- **CSI driver required**: Velero FSB does NOT support `hostPath` PVs (rancher `local-path` SC creates these). Must install `csi-driver-host-path` (kubernetes-csi/csi-driver-host-path) and use a CSI-backed StorageClass for PVCs to be backed up.
- **k0s path patches**: node-agent DaemonSet and csi-driver-host-path need kubelet paths patched to `/var/lib/k0s/kubelet/...` instead of the default `/var/lib/kubelet/...`. `just velero-install` handles this automatically.
- **SecurityContext for csi-hostpath PVs**: SurrealDB pod must run as root (`runAsUser: 0, fsGroup: 0`) for csi-hostpath PV permissions, or set `fsGroup` to match the surreal binary's UID.
- **Cross-namespace ownership**: operator creates Velero CRs in the `velero` namespace; Kubernetes forbids cross-namespace owner references. Track via labels (`surrealdb.io/backup-name`, `surrealdb.io/namespace`) instead.
- **BackupSchedule → VeleroSchedule**: `BackupScheduleController` no longer runs its own cron ticker — it creates a `velero.io/Schedule` CR. Velero spawns `velero.io/Backup` CRs on schedule; the controller mirrors those back as `surrealdb.io/Backup` CRs so our retention/GC pipeline still applies.
- **Velero Backup phase mapping**:
  | Velero phase | Our condition |
  |---|---|
  | New, Queued, InProgress, WaitingForPluginOperations | Synchronizing=True |
  | Completed | Complete=True, Synchronizing=False |
  | Failed, PartiallyFailed, FailedValidation | Failed=True |
- **BSL per BackupDestination**: `BackupDestinationController` owns one `BackupStorageLocation` in the velero namespace per destination CR. The BSL points at the JuiceFS S3 gateway (or any S3-compatible endpoint).
- **SSA-patch pattern**: JSON merge / SSA patches via `IKubernetes.CustomObjects.PatchNamespacedCustomObjectAsync` are used for every external CRD touched by the operator (Velero Backup, Restore, Schedule, BSL; cert-manager Certificate; TiDB v2 Cluster/PDGroup/TiKVGroup). Required because typed serialization drops fields that aren't in `SourceGenerationContext`.

### KubernetesClient JSON Serialization
- KubernetesClient 19.x uses `JsonTypeInfoResolver.Combine(SourceGenerationContext.Default, new DefaultJsonTypeInfoResolver())`
- `SourceGenerationContext` only knows built-in V1* types — custom CRD stub properties may be silently dropped during serialization
- Workaround: use `IKubernetes.CustomObjects.PatchNamespacedCustomObjectAsync` with JSON merge patches for fields dropped by typed serialization
- This affects ALL external CRD stubs (Velero CRs, Certificate, etc.) where we add properties not in the upstream type definition

### JuiceFS S3 Gateway (for backup E2E testing)
- Deploy via **raw manifests** (NOT Helm — chart's init container lacks volume mounts, breaks SQLite mode)
- Image: `juicedata/mount:ce-v1.3.1` (latest CE, multi-arch, published 2025-12-03)
- SQLite metadata (`sqlite3:///data/meta.db`) + local disk objects (`/var/jfs`) — zero external deps
- Auth: `MINIO_ROOT_USER`/`MINIO_ROOT_PASSWORD` env vars
- Ports: 9000 (S3 API), 9567 (metrics)
- Service name: `juicefs-s3-gateway.juicefs` (namespace: juicefs)
- **Critical**: init container MUST have same volume mounts as main container for SQLite
- S3 bucket name = JuiceFS volume name (e.g., `myjfs` from `juicefs format ... myjfs`), not arbitrary

## Infrastructure on k0s
| Component | Namespace | Status |
|-----------|-----------|--------|
| TiDB Operator v2 | tidb-admin | Installed |
| cert-manager | cert-manager | Installed |
| SonarQube | sonarqube | Installed (NodePort) |
| SurrealDB Operator | surrealdb-operator-system | Deployed |
| JuiceFS S3 Gateway | juicefs | Deployed (raw manifests, service: juicefs-s3-gateway.juicefs:9000) |
| Velero v1.18 | velero | Installed (node-agent DS, aws plugin, k0s paths patched) |
| csi-driver-host-path | kube-system | Installed (CSI driver required for Velero FSB on k0s) |

## Architecture
See [ARCHITECTURE.md](ARCHITECTURE.md), [DESIGN.md](DESIGN.md), and `docs/research/` (11 research docs).

## Research Documents
| # | Topic |
|---|-------|
| 01 | SurrealDB deployment architecture |
| 02 | TiKV operator architecture (v1) |
| 03 | KubeOps SDK patterns |
| 05 | Helm chart analysis |
| 06 | SurrealDB .NET SDK |
| 07 | cert-manager integration |
| 08 | Backup system redesign (3-CRD) |
| 09 | Code quality (SonarQube) |
| 10 | TiDB Operator v2 migration |
| 12 | Velero architecture reference |
| 13 | Velero migration plan (executed) |
