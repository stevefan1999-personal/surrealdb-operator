# Velero Architecture and Migration Reference

**Velero version covered: v1.18 (current as of 2026-04)**
**Source**: https://velero.io/docs/v1.18/

This document is the primary reference for migrating or extending the SurrealDB Operator's backup
subsystem to use Velero instead of (or alongside) VolSync. It covers architecture, CRD schemas,
installation on k0s with JuiceFS S3 gateway, C# type stubs matching the project's external-CRD
pattern, and a complete VolSync-to-Velero concept mapping.

---

## Table of Contents

1. [Architecture Overview](#1-architecture-overview)
2. [Core CRDs](#2-core-crds)
3. [Plugin Model](#3-plugin-model)
4. [Backup Process](#4-backup-process)
5. [Restore Process](#5-restore-process)
6. [Volume Backup Strategies](#6-volume-backup-strategies)
7. [Installation on k0s](#7-installation-on-k0s)
8. [CRD Schema Reference with YAML Examples](#8-crd-schema-reference-with-yaml-examples)
9. [Lifecycle and Status](#9-lifecycle-and-status)
10. [C# Type Stubs](#10-c-type-stubs)
11. [Migration from VolSync](#11-migration-from-volsync)
12. [Pre/Post Backup Hooks](#12-prepost-backup-hooks)
13. [Known Issues and Gotchas](#13-known-issues-and-gotchas)

---

## 1. Architecture Overview

Velero is a Kubernetes-native disaster recovery and backup tool. Every operation — on-demand backup,
scheduled backup, restore — is expressed as a Kubernetes Custom Resource stored in etcd. The Velero
server watches these CRs and drives the underlying work through a set of reconciliation controllers.

**Source**: https://velero.io/docs/v1.18/how-velero-works/

### Server Components

| Component | Type | Responsibility |
|-----------|------|---------------|
| `velero` deployment | Deployment | Houses all controllers; one replica |
| `node-agent` | DaemonSet | Hosts FSB (file-system backup) and CSI data-movement on each node |
| BackupController | Controller (in deployment) | Validates Backup CRs, drives discovery + upload |
| RestoreController | Controller (in deployment) | Validates Restore CRs, drives tarball download + resource recreation |
| ScheduleController | Controller (in deployment) | Evaluates cron expressions, creates Backup CRs on schedule |
| GCController | Controller (in deployment) | Expires and garbage-collects backups past their TTL |
| BackupStorageLocationController | Controller (in deployment) | Periodically validates BSL availability |
| DataUploadController | Controller (in node-agent) | Per-node handler for CSI snapshot data movement upload |
| DataDownloadController | Controller (in node-agent) | Per-node handler for CSI snapshot data movement download |

### Control Flow Summary

```
User/Operator creates Backup CR
        ↓
BackupController: validate → discover resources via API server
        ↓
Per-resource: BackupItemAction plugins run
        ↓
PVs: snapshot via VolumeSnapshotter plugin OR FSB via node-agent OR CSI snapshot
        ↓
Tarball (.tar.gz) + metadata uploaded to ObjectStore plugin (BSL)
        ↓
Backup CR status updated: Completed / PartiallyFailed / Failed
```

---

## 2. Core CRDs

All CRDs live in the `velero.io/v1` API group and are namespace-scoped to the Velero installation
namespace (default: `velero`).

| CRD Kind | Purpose |
|----------|---------|
| `Backup` | Single on-demand or scheduled backup run |
| `Restore` | Restore operation from a named Backup |
| `Schedule` | Cron-based recurring Backup |
| `BackupStorageLocation` (BSL) | WHERE to store backup tarballs (S3, GCS, Azure Blob, etc.) |
| `VolumeSnapshotLocation` (VSL) | WHERE to store volume snapshots (cloud provider disk snapshots) |
| `DeleteBackupRequest` | Async deletion of a Backup and its artifacts |
| `PodVolumeBackup` | Internal CR tracking a single pod-volume FSB upload (managed by Velero) |
| `PodVolumeRestore` | Internal CR tracking a single pod-volume FSB download (managed by Velero) |
| `DataUpload` | CSI data-movement upload job for one volume snapshot |
| `DataDownload` | CSI data-movement download job for one volume restore |
| `BackupRepository` | Tracks a Kopia/Restic backup repository per namespace per BSL |

`PodVolumeBackup`, `PodVolumeRestore`, `DataUpload`, `DataDownload`, and `BackupRepository` are
created and managed internally by Velero; operators should not create them directly but may need to
watch them for status polling.

---

## 3. Plugin Model

**Source**: https://velero.io/docs/v1.18/custom-plugins/

Velero uses a binary plugin protocol over gRPC. Plugins are packaged as container images. At install
time, plugin containers are declared as **init containers** on the Velero deployment pod. Each init
container copies its plugin binary into a shared `emptyDir` volume that the Velero server reads at
startup.

### Plugin Kinds

| Kind | Interface | Purpose |
|------|-----------|---------|
| `ObjectStore` | `velero.io/object-store` | Read/write backup tarballs and metadata to blob storage |
| `VolumeSnapshotter` | `velero.io/volume-snapshotter` | Create, describe, and delete cloud disk snapshots |
| `BackupItemAction` | `velero.io/backup-item-action` | Intercept individual resources during backup (e.g., CSI PVC snapshotting) |
| `RestoreItemAction` | `velero.io/restore-item-action` | Intercept individual resources during restore (e.g., re-map image registries) |
| `DeleteItemAction` | `velero.io/delete-item-action` | Custom cleanup logic when a Backup is deleted |
| `ItemBlockAction` | `velero.io/item-block-action` | Group related resources into a single backup block for hook coordination |

### Plugin Naming Convention

Plugin names follow the pattern `<dns-subdomain>/<name>` (e.g., `velero.io/aws`,
`example.io/my-plugin`). The prefix must be a valid DNS subdomain. Names must be globally unique
within the Velero server.

### Installing a Plugin

```bash
velero plugin add velero/velero-plugin-for-aws:v1.13.0
```

This patches the Velero Deployment to add the plugin image as an init container. Alternatively,
declare it at install time:

```bash
velero install --plugins velero/velero-plugin-for-aws:v1.13.0 ...
```

The plugin registers handlers via `velero.RegisterObjectStore`, `velero.RegisterVolumeSnapshotter`,
etc. in its `main()` function.

---

## 4. Backup Process

**Source**: https://velero.io/docs/v1.18/how-velero-works/

1. A `Backup` CR is created (by user, operator, or ScheduleController).
2. The BackupController picks it up, sets phase → `InProgress`.
3. The controller queries the Kubernetes API server for all matching resources (applying
   namespace/resource/label filters from the Backup spec).
4. For each resource, registered `BackupItemAction` plugins run. The built-in CSI plugin intercepts
   PVCs backed by CSI drivers and creates `VolumeSnapshot` objects (if `snapshotVolumes: true` or
   `snapshotMoveData: true`).
5. For PVs opted into FSB: the node-agent on the pod's node receives a `PodVolumeBackup` CR and
   streams volume data to the backup repository (Kopia).
6. All collected Kubernetes objects are serialized into a `.tar.gz` tarball and uploaded to the
   configured `BackupStorageLocation` via the ObjectStore plugin.
7. Volume snapshot metadata is included in the tarball. Actual snapshot data lives with the storage
   provider (or, if `snapshotMoveData: true`, is moved to the BSL by a `DataUpload` job).
8. Phase transitions: `New` → `InProgress` → `WaitingForPluginOperations` (if async plugin ops
   pending) → `Completed` / `PartiallyFailed` / `Failed`.

### Backup Artifacts in Object Storage

```
<bucket>/<prefix>/
  backups/
    <backup-name>/
      <backup-name>.tar.gz          # all k8s objects
      <backup-name>-logs.gz         # backup log
      <backup-name>-resource-list.json
      <backup-name>-podvolumebackups.json
      <backup-name>-csi-volumesnapshots.json
      <backup-name>-volumesnapshots.json.gz
      velero-backup.json            # Backup CR spec+status
```

---

## 5. Restore Process

**Source**: https://velero.io/docs/v1.18/restore-reference/

1. A `Restore` CR is created referencing a `backupName` or `scheduleName`.
2. The RestoreController validates the Backup exists and is in `Completed` or `PartiallyFailed`
   state.
3. The tarball is downloaded from the BSL.
4. Resources are filtered (namespace/resource/label selectors from Restore spec).
5. Resources are recreated in a deterministic order:
   `CRDs → Namespaces → StorageClasses → VolumeSnapshots → PersistentVolumes →
    PersistentVolumeClaims → Secrets → ConfigMaps → ServiceAccounts → Pods → ReplicaSets`
6. `RestoreItemAction` plugins run per resource (e.g., re-binding PVs).
7. For FSB volumes: an init container (`velero-restore-helper`) is injected into each restored pod
   to download volume data from the Kopia repository before application containers start.
8. For CSI data-movement: a `DataDownload` CR is created per volume; the node-agent transfers data
   from the BSL.
9. Phase: `New` → `InProgress` → `WaitingForPluginOperations` → `Completed` / `PartiallyFailed` /
   `Failed`.

### Namespace Mapping

```bash
velero restore create my-restore \
  --from-backup my-backup \
  --namespace-mappings source-ns:target-ns,old-ns:new-ns
```

PV `spec.claimRef.namespace` is automatically rewritten to match.

### Existing Resource Policy

| Value | Behavior |
|-------|---------|
| `none` (default) | Skip resources that already exist |
| `update` | Patch existing resources to match backup |

---

## 6. Volume Backup Strategies

### 6.1 File System Backup (FSB) — Recommended for SurrealDB

**Source**: https://velero.io/docs/v1.18/file-system-backup/

FSB streams volume data directly from the pod's filesystem using the **Kopia** uploader
(recommended) or the deprecated Restic uploader.

**Kopia** is the current standard:
- Integrated via two modules: Kopia Uploader (generic filesystem uploader) and Kopia Repository
  (storage abstraction layer).
- Supports incremental backups with deduplication.
- Repository password stored in `velero-repo-credentials` Secret in the Velero namespace.
- One repository per namespace per BSL. S3 path pattern:
  `s3://<bucket>/<prefix>/kopia/<namespace>/`

**Restic** is deprecated as of v1.17:
- v1.15–1.16: backups succeed with warnings
- v1.17–1.18: new backups disabled; existing restores still work
- v1.19+: fully removed

**Requires**: node-agent DaemonSet (`--use-node-agent` install flag).

#### Opt-In vs Opt-Out

**Opt-in** (default): Only volumes explicitly annotated on the pod are backed up by FSB.

```yaml
annotations:
  backup.velero.io/backup-volumes: data,config
```

**Opt-out**: ALL volumes are backed up by FSB unless explicitly excluded. Enable globally:

```bash
velero install --default-volumes-to-fs-backup
```

Or per-backup:

```bash
velero backup create my-backup --default-volumes-to-fs-backup
```

Exclude specific volumes from FSB (they fall back to snapshots):

```yaml
annotations:
  backup.velero.io/backup-volumes-excludes: cache,tmp
```

#### FSB Limitations

- `hostPath` volumes are not supported (local PVs work fine).
- FSB cannot back up orphaned PVC/PV pairs with no running pod — the pod must be scheduled.
- Incremental chains break when non-PVC volumes (e.g., `emptyDir`) are rescheduled to a new node.
- Encryption uses a static, common key per repository — restrict BSL access accordingly.
- Large files or datasets with many small files consume significant node-agent CPU/memory.
- Concurrent restores of multi-volume pods wait until all volumes are bound before starting.

### 6.2 CSI Volume Snapshots

**Source**: https://velero.io/docs/v1.18/csi/

Works by creating Kubernetes `VolumeSnapshot` objects via the CSI external-snapshotter. Only the
snapshot metadata (Kubernetes objects) is stored in the tarball; actual data lives in the storage
provider unless `snapshotMoveData: true` is set.

**Requirements**:
- Kubernetes 1.20+
- CSI driver with snapshot v1 API support
- `EnableCSI` feature flag: `--features=EnableCSI`
- `VolumeSnapshotClass` with appropriate `velero.io/csi-volumesnapshot-class: "true"` label

**VolumeSnapshotClass Selection Priority** (highest to lowest):
1. PVC annotation: `velero.io/csi-volumesnapshot-class`
2. Backup/Schedule annotation: `velero.io/csi-volumesnapshot-class_<driver>`
3. VSC label: `velero.io/csi-volumesnapshot-class: "true"`
4. VSC default annotation: `snapshot.storage.kubernetes.io/is-default-class: "true"`

**Data Movement** (`snapshotMoveData: true`): After CSI snapshot creation, a `DataUpload` CR is
created. The node-agent mounts the snapshot, streams data to the Kopia repository in the BSL, then
deletes the intermediate VolumeSnapshot. This makes snapshots portable across clusters.

### 6.3 Native Cloud Snapshots (EBS, GCP PD, Azure Disk)

Uses the `VolumeSnapshotter` plugin interface. Snapshot data stays in the cloud provider.
Requires a configured `VolumeSnapshotLocation` and the appropriate plugin. Not portable across
cloud providers or regions without `snapshotMoveData`.

### 6.4 Backup Repository per Namespace

For FSB and CSI data-movement, Velero creates one Kopia repository per namespace per BSL. These
are tracked by `BackupRepository` CRs. Repository maintenance (pruning, GC) runs as periodic Jobs
in the Velero namespace.

```
BSL bucket layout for FSB:
  s3://myjfs/kopia/<namespace>/kopia.repository
  s3://myjfs/kopia/<namespace>/p/ (pack files)
  s3://myjfs/kopia/<namespace>/q/ (content index)
```

---

## 7. Installation on k0s

### 7.1 Latest Version

Velero **v1.18** is current as of 2026-04.
Plugin for AWS: `velero/velero-plugin-for-aws:v1.13.0`

### 7.2 Download Velero CLI

```bash
VELERO_VERSION=v1.18.0
curl -L https://github.com/vmware-tanzu/velero/releases/download/${VELERO_VERSION}/velero-${VELERO_VERSION}-linux-amd64.tar.gz \
  | tar xz
sudo mv velero-${VELERO_VERSION}-linux-amd64/velero /usr/local/bin/
velero version
```

### 7.3 Credentials Secret for JuiceFS S3 Gateway

Our JuiceFS S3 gateway: `http://juicefs-s3-gateway.juicefs:9000`, bucket `myjfs`,
credentials `admin` / `12345678`.

```bash
# Create the credentials file
cat > /tmp/velero-credentials << 'EOF'
[default]
aws_access_key_id = admin
aws_secret_access_key = 12345678
EOF

kubectl create namespace velero

kubectl create secret generic velero-bsl-credentials \
  -n velero \
  --from-file=aws=/tmp/velero-credentials
```

### 7.4 Install Without Helm

```bash
velero install \
  --provider aws \
  --plugins velero/velero-plugin-for-aws:v1.13.0 \
  --bucket myjfs \
  --secret-file /tmp/velero-credentials \
  --backup-location-config \
    region=minio,\
    s3ForcePathStyle=true,\
    s3Url=http://juicefs-s3-gateway.juicefs:9000,\
    insecureSkipTLSVerify=true \
  --snapshot-location-config region=minio \
  --use-node-agent \
  --default-volumes-to-fs-backup \
  --uploader-type kopia \
  --features=EnableCSI \
  --dry-run -o yaml > velero-install.yaml

# Review, then apply:
kubectl apply -f velero-install.yaml
```

Key flags explained:

| Flag | Value | Reason |
|------|-------|--------|
| `--provider` | `aws` | JuiceFS S3 gateway is S3-compatible |
| `--plugins` | `velero/velero-plugin-for-aws:v1.13.0` | AWS object store + snapshot plugin |
| `--bucket` | `myjfs` | JuiceFS volume name = S3 bucket name |
| `--backup-location-config region=minio` | `minio` | Fake region required by AWS SDK |
| `--backup-location-config s3ForcePathStyle=true` | `true` | Required for MinIO-style path addressing |
| `--backup-location-config s3Url=...` | gateway URL | Override AWS endpoint |
| `--backup-location-config insecureSkipTLSVerify=true` | `true` | Gateway uses HTTP, not HTTPS |
| `--use-node-agent` | — | Enables FSB and CSI data movement |
| `--default-volumes-to-fs-backup` | — | Opt-out mode: back up all volumes by default |
| `--uploader-type kopia` | `kopia` | Use Kopia (Restic deprecated in v1.17+) |
| `--features=EnableCSI` | — | Enable CSI snapshot BackupItemAction |

### 7.5 RBAC

By default Velero binds to `cluster-admin`. For production, a minimal ClusterRole is:

```yaml
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRole
metadata:
  name: velero
rules:
  # Full access to PersistentVolumes and Namespaces
  - apiGroups: [""]
    resources: [persistentvolumes, namespaces]
    verbs: ["*"]
  # List everything (needed for backup discovery)
  - apiGroups: ["*"]
    resources: ["*"]
    verbs: [get, list, watch]
  # CRD introspection
  - apiGroups: [apiextensions.k8s.io]
    resources: [customresourcedefinitions]
    verbs: [get, list]
  # Full access to velero namespace resources
  - apiGroups: [velero.io]
    resources: ["*"]
    verbs: ["*"]
---
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRoleBinding
metadata:
  name: velero
subjects:
  - kind: ServiceAccount
    name: velero
    namespace: velero
roleRef:
  kind: ClusterRole
  name: velero
  apiGroup: rbac.authorization.k8s.io
```

### 7.6 Verify Installation

```bash
# Check all pods running
kubectl get pods -n velero

# Validate BSL is Available
velero backup-location get

# Test backup
velero backup create test-backup --include-namespaces default --wait
velero backup describe test-backup
```

### 7.7 node-agent DaemonSet

The node-agent DaemonSet is automatically created by `velero install --use-node-agent`. It mounts:
- `/var/lib/kubelet/pods` (hostPath) to access pod volume data

On k0s the kubelet root is the standard `/var/lib/kubelet`, so no path override is needed. If you
run a custom kubelet root, use `--kubelet-root-dir`.

---

## 8. CRD Schema Reference with YAML Examples

### 8.1 BackupStorageLocation

**Source**: https://velero.io/docs/v1.18/api-types/backupstoragelocation/
**AWS plugin params**: https://github.com/vmware-tanzu/velero-plugin-for-aws/blob/main/backupstoragelocation.md

```yaml
apiVersion: velero.io/v1
kind: BackupStorageLocation
metadata:
  name: juicefs-default
  namespace: velero
spec:
  # Plugin provider name (matches the AWS object store plugin)
  provider: aws

  objectStorage:
    # S3 bucket = JuiceFS volume name
    bucket: myjfs
    # Optional path prefix within the bucket
    prefix: velero

  # AWS plugin config keys for S3-compatible endpoints
  config:
    region: minio                                          # required by SDK; any value works
    s3ForcePathStyle: "true"                               # CRITICAL: MinIO requires path-style
    s3Url: http://juicefs-s3-gateway.juicefs:9000          # override S3 endpoint
    insecureSkipTLSVerify: "true"                          # gateway is HTTP-only
    checksumAlgorithm: ""                                  # disable checksum (JuiceFS compat)

  # ReadWrite (default) or ReadOnly
  accessMode: ReadWrite

  # How often to sync backup list from storage (default: 1m)
  backupSyncPeriod: 1m

  # How often to validate storage is reachable (default: 1m)
  validationFrequency: 1m

  # Reference to the credentials secret
  credential:
    name: velero-bsl-credentials
    key: aws
```

**All S3-compatible config keys** (from velero-plugin-for-aws):

| Key | Default | Description |
|-----|---------|-------------|
| `region` | — | AWS region or fake value for non-AWS (required) |
| `s3ForcePathStyle` | `false` | Use `http://host/bucket/key` instead of `http://bucket.host/key` |
| `s3Url` | AWS default | Override S3 endpoint URL |
| `publicUrl` | — | Alternate URL for generating download links |
| `serverSideEncryption` | — | SSE algorithm (e.g., `AES256`, `aws:kms`) |
| `kmsKeyId` | — | KMS key ID or ARN for SSE-KMS |
| `insecureSkipTLSVerify` | `false` | Skip TLS certificate verification |
| `checksumAlgorithm` | `CRC32` | Upload checksum algorithm; set `""` to disable |
| `tagging` | — | Tag objects (e.g., `Key1=Value1&Key2=Value2`) |
| `customerKeyEncryptionFile` | — | Path to SSE-C key file |
| `customerKeyEncryptionSecret` | — | Secret ref for SSE-C key |

### 8.2 VolumeSnapshotLocation

**Source**: https://velero.io/docs/v1.18/api-types/volumesnapshotlocation/

```yaml
apiVersion: velero.io/v1
kind: VolumeSnapshotLocation
metadata:
  name: aws-default
  namespace: velero
spec:
  # Plugin provider name
  provider: aws

  # Provider-specific configuration
  config:
    region: us-east-1

  # Optional credentials override (defaults to Velero deployment credentials)
  credential:
    name: cloud-credentials
    key: aws
```

For purely FSB-based backups (no cloud disk snapshots), a VSL is not required.

### 8.3 Backup

**Source**: https://velero.io/docs/v1.18/api-types/backup/

```yaml
apiVersion: velero.io/v1
kind: Backup
metadata:
  name: surrealdb-backup-20260419
  namespace: velero
spec:
  # --- Storage ---
  storageLocation: juicefs-default       # BackupStorageLocation name
  volumeSnapshotLocations: []            # Not needed for FSB-only

  # --- Namespace selection ---
  includedNamespaces:
    - surrealdb-production
  excludedNamespaces: []

  # --- Resource selection ---
  includedResources: []                  # empty = all resources
  excludedResources:
    - events
    - events.events.k8s.io

  # --- Label filter (optional) ---
  labelSelector:
    matchLabels:
      app.kubernetes.io/part-of: surrealdb

  # --- Volume backup ---
  defaultVolumesToFsBackup: true         # opt-out FSB mode
  snapshotVolumes: false                 # disable cloud snapshots
  snapshotMoveData: false                # no CSI data movement

  # --- Lifecycle ---
  ttl: 720h                              # 30 days

  # --- Hooks (pre/post commands in pods) ---
  hooks:
    resources:
      - name: surrealdb-freeze
        includedNamespaces:
          - surrealdb-production
        labelSelector:
          matchLabels:
            app.kubernetes.io/name: surrealdb
        pre:
          - exec:
              container: surrealdb
              command:
                - /bin/sh
                - -c
                - |
                  # RocksDB freeze: flush WAL and mark read-only
                  kill -SIGSTOP 1
              onError: Fail
              timeout: 60s
        post:
          - exec:
              container: surrealdb
              command:
                - /bin/sh
                - -c
                - kill -SIGCONT 1
              onError: Continue
              timeout: 30s

  # --- Performance ---
  uploaderConfig:
    parallelFilesUpload: 10

  # --- CSI timeout ---
  csiSnapshotTimeout: 10m

  # --- Async plugin op timeout ---
  itemOperationTimeout: 4h
```

**Spec field reference**:

| Field | Type | Description |
|-------|------|-------------|
| `storageLocation` | string | Name of BackupStorageLocation |
| `volumeSnapshotLocations` | []string | Names of VolumeSnapshotLocations |
| `includedNamespaces` | []string | Namespaces to back up; glob patterns supported; default all |
| `excludedNamespaces` | []string | Namespaces to exclude; glob patterns supported |
| `includedResources` | []string | Resource types to include (e.g., `pods`, `deployments.apps`) |
| `excludedResources` | []string | Resource types to exclude |
| `includedClusterScopedResources` | []string | Cluster-scoped resources to include |
| `excludedClusterScopedResources` | []string | Cluster-scoped resources to exclude |
| `includedNamespaceScopedResources` | []string | Namespace-scoped resources to include |
| `excludedNamespaceScopedResources` | []string | Namespace-scoped resources to exclude |
| `labelSelector` | LabelSelector | Include only resources matching this selector |
| `orLabelSelectors` | []LabelSelector | Include resources matching ANY selector (mutually exclusive with labelSelector) |
| `includeClusterResources` | *bool | `true`/`false`/`nil` (auto) |
| `snapshotVolumes` | *bool | Create cloud provider volume snapshots |
| `defaultVolumesToFsBackup` | bool | Opt-out FSB mode for all pod volumes |
| `snapshotMoveData` | bool | Move CSI snapshot data to BSL |
| `datamover` | string | Data mover name (default: `"velero"`) |
| `storageLocation` | string | BSL name |
| `ttl` | duration | Backup expiration (default: 720h / 30 days) |
| `hooks` | BackupHooks | Pre/post exec hooks in pod containers |
| `orderedResources` | map[string]string | Explicit backup ordering per resource type |
| `csiSnapshotTimeout` | duration | Timeout waiting for CSI VolumeSnapshot to be ready (default: 10m) |
| `itemOperationTimeout` | duration | Timeout for async plugin operations (default: 4h) |
| `uploaderConfig.parallelFilesUpload` | int | FSB parallel upload concurrency |
| `resourcePolicy` | TypedLocalObjectReference | ConfigMap with resource-level backup policies |

### 8.4 Schedule

**Source**: https://velero.io/docs/v1.18/api-types/schedule/

```yaml
apiVersion: velero.io/v1
kind: Schedule
metadata:
  name: surrealdb-nightly
  namespace: velero
spec:
  # Standard cron expression (minute hour dom month dow)
  schedule: "0 2 * * *"          # 02:00 UTC every day

  # Pause without deleting
  paused: false

  # Skip the immediately-due backup when unpausing (useful during maintenance)
  skipImmediately: false

  # When true, deleting this Schedule cascades to delete all its Backup CRs
  useOwnerReferencesInBackup: false

  # Full BackupSpec embedded here
  template:
    storageLocation: juicefs-default
    includedNamespaces:
      - surrealdb-production
    defaultVolumesToFsBackup: true
    snapshotVolumes: false
    ttl: 2160h                   # 90 days
    hooks:
      resources:
        - name: surrealdb-freeze
          includedNamespaces:
            - surrealdb-production
          labelSelector:
            matchLabels:
              app.kubernetes.io/name: surrealdb
          pre:
            - exec:
                container: surrealdb
                command: ["/bin/sh", "-c", "kill -SIGSTOP 1"]
                onError: Fail
                timeout: 60s
          post:
            - exec:
                container: surrealdb
                command: ["/bin/sh", "-c", "kill -SIGCONT 1"]
                onError: Continue
                timeout: 30s
    uploaderConfig:
      parallelFilesUpload: 10

status:
  phase: Enabled                 # New | Enabled | FailedValidation
  lastBackup: "2026-04-19T02:00:00Z"
  lastSkipped: null
  validationErrors: []
```

**Schedule spec field reference**:

| Field | Type | Description |
|-------|------|-------------|
| `schedule` | string | Cron expression |
| `paused` | bool | Suspend without deleting |
| `skipImmediately` | bool | Skip the next due run once; auto-resets to false |
| `useOwnerReferencesInBackup` | bool | Cascade delete backups when schedule is deleted |
| `template` | BackupSpec | Full Backup spec |

### 8.5 Restore

**Source**: https://velero.io/docs/v1.18/api-types/restore/

```yaml
apiVersion: velero.io/v1
kind: Restore
metadata:
  name: surrealdb-restore-20260419
  namespace: velero
spec:
  # Source: reference a specific Backup by name
  backupName: surrealdb-backup-20260419
  # OR reference a Schedule (restores from most recent completed backup):
  # scheduleName: surrealdb-nightly

  # --- Namespace selection ---
  includedNamespaces:
    - surrealdb-production
  excludedNamespaces: []

  # --- Namespace mapping (restore to different namespace) ---
  # namespaceMapping:
  #   surrealdb-production: surrealdb-staging

  # --- Resource selection ---
  includedResources: []
  excludedResources:
    - nodes
    - events
    - events.events.k8s.io
    - backups.velero.io
    - restores.velero.io

  # --- Volume restoration ---
  restorePVs: true               # restore PVs from snapshots

  # --- Existing resource behavior ---
  existingResourcePolicy: none   # none (skip) | update (patch)

  # --- NodePort preservation ---
  preserveNodePorts: false

  # --- Cluster-scoped resources ---
  includeClusterResources: null  # null = auto (include if restoring all namespaces)

  # --- Restore hooks ---
  hooks:
    resources:
      - name: wait-for-db
        includedNamespaces:
          - surrealdb-production
        labelSelector:
          matchLabels:
            app.kubernetes.io/name: surrealdb
        postHooks:
          - exec:
              container: surrealdb
              command:
                - /bin/sh
                - -c
                - "until surreal is-ready; do sleep 2; done"
              waitTimeout: 5m
              execTimeout: 60s
              onError: Fail

  # --- Async plugin op timeout ---
  itemOperationTimeout: 4h

  # --- Parallel download for FSB ---
  uploaderConfig:
    parallelFilesDownload: 10
    writeSparseFiles: false
```

**Restore spec field reference**:

| Field | Type | Description |
|-------|------|-------------|
| `backupName` | string | Specific Backup to restore from |
| `scheduleName` | string | Schedule name; uses most recent successful backup |
| `includedNamespaces` | []string | Namespaces to restore |
| `excludedNamespaces` | []string | Namespaces to skip |
| `namespaceMapping` | map[string]string | Remap `source: target` namespace pairs |
| `includedResources` | []string | Resource types to restore |
| `excludedResources` | []string | Resource types to skip |
| `restoreStatus` | RestoreStatusSpec | Which resources should have status restored |
| `includeClusterResources` | *bool | `true`/`false`/`nil` (auto) |
| `labelSelector` | LabelSelector | Filter resources by label |
| `orLabelSelectors` | []LabelSelector | OR-based label filtering |
| `restorePVs` | bool | Restore PVs from snapshots |
| `preserveNodePorts` | bool | Keep original NodePort values |
| `existingResourcePolicy` | string | `none` or `update` |
| `namespaceMapping` | map[string]string | Source → target namespace remapping |
| `resourceModifier` | TypedLocalObjectReference | ConfigMap with JSON patch rules |
| `hooks.resources` | []RestoreResourceHookSpec | Post-restore exec hooks |
| `itemOperationTimeout` | duration | Async operation timeout (default: 4h) |
| `uploaderConfig.parallelFilesDownload` | int | FSB parallel download concurrency |
| `uploaderConfig.writeSparseFiles` | bool | Write sparse files during restore |

---

## 9. Lifecycle and Status

### 9.1 Backup Phases

```
New
 │
 ├─ validation fails ──────────────→ FailedValidation
 │
 └─ validation passes
     │
     └─→ InProgress
           │
           ├─ async plugin ops pending ──→ WaitingForPluginOperations
           │                                  │
           │                                  ├─ some failed ──→ WaitingForPluginOperationsPartiallyFailed
           │                                  │                        │
           │                                  └─ all done ─────────────┤
           │                                                            │
           ├─ finalizing ────────────────────────────────────→ Finalizing
           │                                                     │
           │                                              some failed?
           │                                              │           │
           │                                         FinalizingPartially  (then→ PartiallyFailed)
           │                                              │
           ├─ errors ────────────────────────────────→ Failed
           ├─ warnings only ─────────────────────────→ PartiallyFailed
           └─ clean ─────────────────────────────────→ Completed
```

### 9.2 Backup Status Fields

| Field | Type | Description |
|-------|------|-------------|
| `phase` | string | Current phase (see above) |
| `startTimestamp` | *metav1.Time | When backup started |
| `completionTimestamp` | *metav1.Time | When backup completed |
| `expiration` | *metav1.Time | When backup expires (TTL deadline) |
| `version` | int | Backup format version (always 1) |
| `volumeSnapshotsAttempted` | int | Number of volume snapshots attempted |
| `volumeSnapshotsCompleted` | int | Number of volume snapshots completed |
| `backupItemOperationsAttempted` | int | Async BackupItemAction ops attempted |
| `backupItemOperationsCompleted` | int | Async BackupItemAction ops completed |
| `backupItemOperationsFailed` | int | Async BackupItemAction ops failed |
| `warnings` | int | Warning count during backup |
| `errors` | int | Error count during backup |
| `failureReason` | string | Root cause if phase is Failed |
| `validationErrors` | []string | Validation error messages |
| `progress` | BackupProgress | `{totalItems, itemsBackedUp}` |

### 9.3 Restore Phases

```
New → FailedValidation
New → InProgress → WaitingForPluginOperations → Completed
                                               → PartiallyFailed
                 → Failed
                 → PartiallyFailed
```

### 9.4 Schedule Phases

| Phase | Meaning |
|-------|---------|
| `New` | Just created, not yet validated |
| `Enabled` | Valid and active |
| `FailedValidation` | Cron expression or template invalid |

### 9.5 Polling Backup Completion Programmatically

Using `kubectl` / raw Kubernetes client:

```csharp
// Poll until phase is terminal
var backup = await k8s.CustomObjects.GetNamespacedCustomObjectAsync(
    "velero.io", "v1", "velero", "backups", backupName);

// Terminal phases: Completed, PartiallyFailed, Failed, FailedValidation
```

Using the Velero CLI:

```bash
velero backup wait my-backup --timeout 30m
# exits 0 on Completed, non-zero on failure
```

Using `kubectl wait`:

```bash
kubectl wait backup/my-backup -n velero \
  --for=jsonpath='{.status.phase}'=Completed \
  --timeout=30m
```

---

## 10. C# Type Stubs

These stubs follow the project pattern established in
`SurrealDb.Operator.Crd/External/ReplicationSource.cs` and `TikvCluster.cs`:
- `[KubernetesEntity]` with explicit `ApiVersion`/`Kind` set in constructor
- `CustomKubernetesEntity<TSpec, TStatus>`
- Only fields this operator creates or reads are modelled

Place these in `SurrealDb.Operator.Crd/External/`.

### 10.1 Backup.cs

```csharp
using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub type for Velero's Backup CR (velero.io/v1).
/// Models the fields this operator creates and polls for status.
/// Full spec: https://velero.io/docs/v1.18/api-types/backup/
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "Backup")]
[EntityScope(EntityScope.Namespaced)]
public partial class VeleroBackup : CustomKubernetesEntity<VeleroBackup.BackupSpec, VeleroBackup.BackupStatus>
{
  public VeleroBackup()
  {
    ApiVersion = "velero.io/v1";
    Kind = "Backup";
  }

  public class BackupSpec
  {
    /// <summary>Name of the BackupStorageLocation to use.</summary>
    public string? StorageLocation { get; set; }

    /// <summary>Namespaces to include. Empty = all namespaces.</summary>
    public List<string>? IncludedNamespaces { get; set; }

    /// <summary>Namespaces to exclude.</summary>
    public List<string>? ExcludedNamespaces { get; set; }

    /// <summary>Resource types to include (e.g., "pods", "persistentvolumeclaims").</summary>
    public List<string>? IncludedResources { get; set; }

    /// <summary>Resource types to exclude.</summary>
    public List<string>? ExcludedResources { get; set; }

    /// <summary>Only resources with these labels are included.</summary>
    public V1LabelSelector? LabelSelector { get; set; }

    /// <summary>Include cluster-scoped resources. null = auto-detect.</summary>
    public bool? IncludeClusterResources { get; set; }

    /// <summary>Back up all pod volumes via file system backup (opt-out mode).</summary>
    public bool? DefaultVolumesToFsBackup { get; set; }

    /// <summary>Create cloud provider volume snapshots.</summary>
    public bool? SnapshotVolumes { get; set; }

    /// <summary>Move CSI snapshot data into the BSL (portable cross-cluster).</summary>
    public bool? SnapshotMoveData { get; set; }

    /// <summary>Backup expiry duration (e.g., "720h" = 30 days).</summary>
    public string? Ttl { get; set; }

    /// <summary>Pre/post backup hook specs.</summary>
    public BackupHooks? Hooks { get; set; }

    /// <summary>Timeout waiting for CSI VolumeSnapshot readiness (default: 10m).</summary>
    public string? CsiSnapshotTimeout { get; set; }

    /// <summary>Timeout for async plugin operations (default: 4h).</summary>
    public string? ItemOperationTimeout { get; set; }

    /// <summary>Parallel upload concurrency for FSB.</summary>
    public UploaderConfig? UploaderConfig { get; set; }
  }

  public class BackupHooks
  {
    /// <summary>Per-resource hook definitions.</summary>
    public List<BackupResourceHookSpec>? Resources { get; set; }
  }

  public class BackupResourceHookSpec
  {
    /// <summary>Identifier for this hook definition.</summary>
    public string Name { get; set; } = "";

    /// <summary>Namespaces this hook applies to.</summary>
    public List<string>? IncludedNamespaces { get; set; }

    /// <summary>Label selector to target specific pods.</summary>
    public V1LabelSelector? LabelSelector { get; set; }

    /// <summary>Commands to run before backup snapshot.</summary>
    public List<BackupExecHook>? Pre { get; set; }

    /// <summary>Commands to run after backup snapshot.</summary>
    public List<BackupExecHook>? Post { get; set; }
  }

  public class BackupExecHook
  {
    /// <summary>Exec hook definition.</summary>
    public ExecHook? Exec { get; set; }
  }

  public class ExecHook
  {
    /// <summary>Container name to exec into. Defaults to first container.</summary>
    public string? Container { get; set; }

    /// <summary>Command and arguments to execute.</summary>
    public List<string>? Command { get; set; }

    /// <summary>Behavior on non-zero exit: "Fail" (default) or "Continue".</summary>
    public string? OnError { get; set; }

    /// <summary>Maximum execution time (e.g., "60s").</summary>
    public string? Timeout { get; set; }
  }

  public class UploaderConfig
  {
    /// <summary>Number of files to upload in parallel during FSB.</summary>
    public int? ParallelFilesUpload { get; set; }
  }

  public class BackupStatus
  {
    /// <summary>Current backup phase.</summary>
    public string? Phase { get; set; }

    /// <summary>When the backup started.</summary>
    public string? StartTimestamp { get; set; }

    /// <summary>When the backup completed.</summary>
    public string? CompletionTimestamp { get; set; }

    /// <summary>When this backup expires (TTL deadline).</summary>
    public string? Expiration { get; set; }

    /// <summary>Number of volume snapshots attempted.</summary>
    public int? VolumeSnapshotsAttempted { get; set; }

    /// <summary>Number of volume snapshots completed.</summary>
    public int? VolumeSnapshotsCompleted { get; set; }

    /// <summary>Warning count during backup.</summary>
    public int? Warnings { get; set; }

    /// <summary>Error count during backup.</summary>
    public int? Errors { get; set; }

    /// <summary>Root cause message if phase is Failed.</summary>
    public string? FailureReason { get; set; }

    /// <summary>Validation error messages.</summary>
    public List<string>? ValidationErrors { get; set; }

    /// <summary>Backup progress counters.</summary>
    public BackupProgress? Progress { get; set; }
  }

  public class BackupProgress
  {
    /// <summary>Total number of items to back up.</summary>
    public int? TotalItems { get; set; }

    /// <summary>Number of items backed up so far.</summary>
    public int? ItemsBackedUp { get; set; }
  }
}
```

### 10.2 Restore.cs

```csharp
using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub type for Velero's Restore CR (velero.io/v1).
/// Full spec: https://velero.io/docs/v1.18/api-types/restore/
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "Restore")]
[EntityScope(EntityScope.Namespaced)]
public partial class VeleroRestore : CustomKubernetesEntity<VeleroRestore.RestoreSpec, VeleroRestore.RestoreStatus>
{
  public VeleroRestore()
  {
    ApiVersion = "velero.io/v1";
    Kind = "Restore";
  }

  public class RestoreSpec
  {
    /// <summary>Name of the Backup CR to restore from.</summary>
    public string? BackupName { get; set; }

    /// <summary>Name of a Schedule; restores from its most recent successful backup.</summary>
    public string? ScheduleName { get; set; }

    /// <summary>Namespaces to restore.</summary>
    public List<string>? IncludedNamespaces { get; set; }

    /// <summary>Namespaces to exclude.</summary>
    public List<string>? ExcludedNamespaces { get; set; }

    /// <summary>Remap source namespaces to target namespaces.</summary>
    public Dictionary<string, string>? NamespaceMapping { get; set; }

    /// <summary>Resource types to restore.</summary>
    public List<string>? IncludedResources { get; set; }

    /// <summary>Resource types to exclude.</summary>
    public List<string>? ExcludedResources { get; set; }

    /// <summary>Filter restored resources by label.</summary>
    public V1LabelSelector? LabelSelector { get; set; }

    /// <summary>Whether to restore PersistentVolumes from snapshots.</summary>
    public bool? RestorePVs { get; set; }

    /// <summary>Behavior for resources that already exist: "none" (skip) or "update" (patch).</summary>
    public string? ExistingResourcePolicy { get; set; }

    /// <summary>Include cluster-scoped resources. null = auto.</summary>
    public bool? IncludeClusterResources { get; set; }

    /// <summary>Preserve original NodePort assignments.</summary>
    public bool? PreserveNodePorts { get; set; }

    /// <summary>Post-restore hooks.</summary>
    public RestoreHooks? Hooks { get; set; }

    /// <summary>Timeout for async plugin operations (default: 4h).</summary>
    public string? ItemOperationTimeout { get; set; }

    /// <summary>Parallel download and sparse-file settings.</summary>
    public RestoreUploaderConfig? UploaderConfig { get; set; }
  }

  public class RestoreHooks
  {
    public List<RestoreResourceHookSpec>? Resources { get; set; }
  }

  public class RestoreResourceHookSpec
  {
    public string Name { get; set; } = "";
    public List<string>? IncludedNamespaces { get; set; }
    public V1LabelSelector? LabelSelector { get; set; }

    /// <summary>Hooks executed after resources are restored.</summary>
    public List<RestoreResourceHook>? PostHooks { get; set; }
  }

  public class RestoreResourceHook
  {
    /// <summary>Init container injection hook.</summary>
    public RestoreInitHook? Init { get; set; }

    /// <summary>Exec command hook in a running container.</summary>
    public RestoreExecHook? Exec { get; set; }
  }

  public class RestoreInitHook
  {
    /// <summary>Init containers to prepend before application containers start.</summary>
    public List<V1Container>? InitContainers { get; set; }
  }

  public class RestoreExecHook
  {
    /// <summary>Container to exec into. Defaults to first container.</summary>
    public string? Container { get; set; }

    /// <summary>Command to run.</summary>
    public List<string>? Command { get; set; }

    /// <summary>How long to wait for the container to be ready before executing.</summary>
    public string? WaitTimeout { get; set; }

    /// <summary>Maximum execution time.</summary>
    public string? ExecTimeout { get; set; }

    /// <summary>"Fail" or "Continue" (default: Continue).</summary>
    public string? OnError { get; set; }
  }

  public class RestoreUploaderConfig
  {
    /// <summary>Parallel download concurrency for FSB.</summary>
    public int? ParallelFilesDownload { get; set; }

    /// <summary>Write sparse files during restore.</summary>
    public bool? WriteSparseFiles { get; set; }
  }

  public class RestoreStatus
  {
    /// <summary>Current restore phase.</summary>
    public string? Phase { get; set; }

    /// <summary>Validation error messages.</summary>
    public List<string>? ValidationErrors { get; set; }

    /// <summary>Total RestoreItemAction operations attempted.</summary>
    public int? RestoreItemOperationsAttempted { get; set; }

    /// <summary>RestoreItemAction operations completed successfully.</summary>
    public int? RestoreItemOperationsCompleted { get; set; }

    /// <summary>RestoreItemAction operations that failed.</summary>
    public int? RestoreItemOperationsFailed { get; set; }

    /// <summary>Warning count during restore.</summary>
    public int? Warnings { get; set; }

    /// <summary>Error count during restore.</summary>
    public int? Errors { get; set; }

    /// <summary>Root cause if the entire restore failed.</summary>
    public string? FailureReason { get; set; }
  }
}
```

### 10.3 Schedule.cs

```csharp
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub type for Velero's Schedule CR (velero.io/v1).
/// Full spec: https://velero.io/docs/v1.18/api-types/schedule/
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "Schedule")]
[EntityScope(EntityScope.Namespaced)]
public partial class VeleroSchedule : CustomKubernetesEntity<VeleroSchedule.ScheduleSpec, VeleroSchedule.ScheduleStatus>
{
  public VeleroSchedule()
  {
    ApiVersion = "velero.io/v1";
    Kind = "Schedule";
  }

  public class ScheduleSpec
  {
    /// <summary>Cron expression (e.g., "0 2 * * *" for 02:00 UTC daily).</summary>
    public string Schedule { get; set; } = "";

    /// <summary>When true, no new backups are created.</summary>
    public bool? Paused { get; set; }

    /// <summary>Skip the immediately-due run once (auto-resets to false after skip).</summary>
    public bool? SkipImmediately { get; set; }

    /// <summary>When true, deleting this Schedule also deletes all owned Backup CRs.</summary>
    public bool? UseOwnerReferencesInBackup { get; set; }

    /// <summary>Template for each Backup that this schedule creates.</summary>
    public VeleroBackup.BackupSpec Template { get; set; } = new();
  }

  public class ScheduleStatus
  {
    /// <summary>Schedule phase: New | Enabled | FailedValidation.</summary>
    public string? Phase { get; set; }

    /// <summary>Timestamp of the last backup created by this schedule.</summary>
    public string? LastBackup { get; set; }

    /// <summary>Timestamp of the last skipped backup (via skipImmediately).</summary>
    public string? LastSkipped { get; set; }

    /// <summary>Validation error messages.</summary>
    public List<string>? ValidationErrors { get; set; }
  }
}
```

### 10.4 BackupStorageLocation.cs

```csharp
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub type for Velero's BackupStorageLocation CR (velero.io/v1).
/// Full spec: https://velero.io/docs/v1.18/api-types/backupstoragelocation/
/// AWS plugin params: https://github.com/vmware-tanzu/velero-plugin-for-aws/blob/main/backupstoragelocation.md
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "BackupStorageLocation")]
[EntityScope(EntityScope.Namespaced)]
public partial class BackupStorageLocation : CustomKubernetesEntity<BackupStorageLocation.BslSpec, BackupStorageLocation.BslStatus>
{
  public BackupStorageLocation()
  {
    ApiVersion = "velero.io/v1";
    Kind = "BackupStorageLocation";
  }

  public class BslSpec
  {
    /// <summary>Storage provider plugin name (e.g., "aws", "gcp", "azure").</summary>
    public string Provider { get; set; } = "";

    /// <summary>Object storage bucket and prefix configuration.</summary>
    public ObjectStorageLocation ObjectStorage { get; set; } = new();

    /// <summary>Provider-specific key-value configuration pairs.</summary>
    public Dictionary<string, string>? Config { get; set; }

    /// <summary>"ReadWrite" (default) or "ReadOnly".</summary>
    public string? AccessMode { get; set; }

    /// <summary>How often to sync backup list from storage (e.g., "1m").</summary>
    public string? BackupSyncPeriod { get; set; }

    /// <summary>How often to validate storage connectivity (e.g., "1m").</summary>
    public string? ValidationFrequency { get; set; }

    /// <summary>Reference to a Secret containing storage credentials.</summary>
    public SecretKeySelector? Credential { get; set; }
  }

  public class ObjectStorageLocation
  {
    /// <summary>Target bucket name.</summary>
    public string Bucket { get; set; } = "";

    /// <summary>Optional path prefix within the bucket.</summary>
    public string? Prefix { get; set; }

    /// <summary>Reference to a Secret containing a CA certificate bundle.</summary>
    public SecretKeySelector? CaCertRef { get; set; }
  }

  public class SecretKeySelector
  {
    /// <summary>Name of the Kubernetes Secret.</summary>
    public string Name { get; set; } = "";

    /// <summary>Key within the Secret's data map.</summary>
    public string Key { get; set; } = "";
  }

  public class BslStatus
  {
    /// <summary>Availability phase: Available | Unavailable.</summary>
    public string? Phase { get; set; }

    /// <summary>Human-readable message about the current state.</summary>
    public string? Message { get; set; }

    /// <summary>Timestamp of the last storage validation attempt.</summary>
    public string? LastValidationTime { get; set; }

    /// <summary>Timestamp of the last successful sync.</summary>
    public string? LastSyncedTime { get; set; }
  }
}
```

### 10.5 VolumeSnapshotLocation.cs

```csharp
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub type for Velero's VolumeSnapshotLocation CR (velero.io/v1).
/// Full spec: https://velero.io/docs/v1.18/api-types/volumesnapshotlocation/
/// Only required when using cloud provider volume snapshots (not needed for FSB-only setups).
/// </summary>
[KubernetesEntity(Group = "velero.io", ApiVersion = "v1", Kind = "VolumeSnapshotLocation")]
[EntityScope(EntityScope.Namespaced)]
public partial class VolumeSnapshotLocation : CustomKubernetesEntity<VolumeSnapshotLocation.VslSpec, VolumeSnapshotLocation.VslStatus>
{
  public VolumeSnapshotLocation()
  {
    ApiVersion = "velero.io/v1";
    Kind = "VolumeSnapshotLocation";
  }

  public class VslSpec
  {
    /// <summary>Storage provider plugin name (e.g., "aws" for EBS snapshots).</summary>
    public string Provider { get; set; } = "";

    /// <summary>Provider-specific key-value config (e.g., region).</summary>
    public Dictionary<string, string>? Config { get; set; }

    /// <summary>Optional credentials override.</summary>
    public BackupStorageLocation.SecretKeySelector? Credential { get; set; }
  }

  public class VslStatus
  {
    /// <summary>Phase: Available | Unavailable.</summary>
    public string? Phase { get; set; }
  }
}
```

---

## 11. Migration from VolSync

This table maps every VolSync concept used by this operator to its Velero equivalent.

| VolSync Concept | VolSync Field/Object | Velero Equivalent | Notes |
|----------------|---------------------|-------------------|-------|
| `ReplicationSource` | `volsync.backube/v1alpha1` CR | `Backup` (`velero.io/v1`) | One Backup per operation instead of one ReplicationSource per PVC |
| `sourcePVC` | `spec.sourcePVC` | `spec.includedNamespaces` + pod annotation `backup.velero.io/backup-volumes` | Velero backs up at pod level, not raw PVC level |
| `copyMethod` | `spec.restic.copyMethod` | Not applicable — Velero node-agent mounts the volume directly via hostPath | No concept of copy method in Velero FSB |
| `trigger.manual` | `spec.trigger.manual` (unique string) | Create a new `Backup` CR with a unique name | Same pattern: create → poll status → done |
| `trigger.schedule` | `spec.trigger.schedule: "0 */6 * * *"` | `Schedule.spec.schedule: "0 */6 * * *"` | Identical cron syntax |
| `restic.repository` | Secret name with `RESTIC_REPOSITORY` etc. | `BackupStorageLocation.spec.credential` + `spec.config.s3Url` | BSL replaces the Restic repo secret |
| `restic.retain.daily` | `spec.restic.retain.daily: 7` | `Backup.spec.ttl: 168h` | Velero uses a single TTL per backup; no multi-tier retention policy in core (requires external GC or multiple schedules) |
| `restic.pruneIntervalDays` | `spec.restic.pruneIntervalDays: 1` | Automatic — Velero/Kopia runs maintenance jobs; configurable via `--repo-maintenance-job-configmap` | No operator intervention needed |
| `restic.cacheStorageClassName` | `spec.restic.cacheStorageClassName` | `--node-agent-configmap` (node-agent resource config) | Kopia cache is on the node, not a PVC |
| `rclone.rcloneConfig` | Secret with `rclone.conf` | `BackupStorageLocation.spec.credential` | BSL abstracts the transport layer |
| Per-PVC backup (one RS per PVC) | Multiple `ReplicationSource` CRs | Single `Backup` with `includedNamespaces` + pod annotations | Velero groups all volumes in a namespace into one backup atomically |
| `status.lastSyncTime` | `status.lastSyncTime` | `backup.status.completionTimestamp` | Same semantic |
| `status.lastManualSync` | `status.lastManualSync` | `backup.status.phase == Completed` | Poll `.status.phase` instead of matching a token |
| Restic repo secret format | `RESTIC_REPOSITORY`, `RESTIC_PASSWORD` env vars in Secret | AWS credentials file (`[default]\naws_access_key_id=...\naws_secret_access_key=...`) | Completely different format |
| VolSync operator installation | `volsync-system` namespace, Helm chart | `velero` namespace, `velero install` CLI | CLI-first approach; Helm also supported |

### Migration Strategy

1. **Stop creating new ReplicationSource CRs** for the backup path.
2. **Create a BackupStorageLocation** pointing at the existing JuiceFS S3 gateway (same bucket can
   coexist since Velero uses its own prefix).
3. **Annotate SurrealDB pods** with `backup.velero.io/backup-volumes=data` (or use opt-out mode).
4. **Create a Schedule** equivalent to the existing VolSync cron schedule.
5. **Verify** via `velero backup describe` that the first scheduled backup completes.
6. **Remove** VolSync ReplicationSource CRs once Velero backups are confirmed healthy.

---

## 12. Pre/Post Backup Hooks

**Source**: https://velero.io/docs/v1.18/backup-hooks/

Velero hooks are the correct mechanism for the RocksDB freeze pattern (equivalent to scaling the
deployment to 0 in the VolSync approach, but without downtime).

### 12.1 Pod Annotation Hooks

Apply directly to the pod spec. Velero reads these at backup time.

```yaml
# In the SurrealDB pod template annotations:
annotations:
  # Pre-backup: freeze RocksDB WAL
  pre.hook.backup.velero.io/container: surrealdb
  pre.hook.backup.velero.io/command: '["/bin/sh", "-c", "kill -SIGSTOP 1"]'
  pre.hook.backup.velero.io/on-error: Fail
  pre.hook.backup.velero.io/timeout: 60s

  # Post-backup: unfreeze
  post.hook.backup.velero.io/container: surrealdb
  post.hook.backup.velero.io/command: '["/bin/sh", "-c", "kill -SIGCONT 1"]'
  post.hook.backup.velero.io/on-error: Continue
  post.hook.backup.velero.io/timeout: 30s
```

**All pre-hook annotation keys**:

| Annotation | Default | Description |
|-----------|---------|-------------|
| `pre.hook.backup.velero.io/container` | first container | Container to exec into |
| `pre.hook.backup.velero.io/command` | — | Command (JSON array string or single string) |
| `pre.hook.backup.velero.io/on-error` | `Fail` | `Fail` or `Continue` on non-zero exit |
| `pre.hook.backup.velero.io/timeout` | `30s` | Maximum execution time |

**All post-hook annotation keys**: identical structure with `post.hook.backup.velero.io/` prefix.

### 12.2 Command Execution Details

Commands are **not** executed through a shell. To use shell features:

```yaml
# Wrong: shell features won't work
pre.hook.backup.velero.io/command: 'echo hello && echo world'

# Correct: explicit shell
pre.hook.backup.velero.io/command: '["/bin/sh", "-c", "echo hello && echo world"]'
```

### 12.3 Backup Spec Hooks (alternative to annotations)

Specify hooks in the `Backup.spec.hooks.resources` field to avoid modifying pod annotations:

```yaml
spec:
  hooks:
    resources:
      - name: surrealdb-rocksdb-freeze
        includedNamespaces:
          - surrealdb-production
        labelSelector:
          matchLabels:
            app.kubernetes.io/name: surrealdb
        pre:
          - exec:
              container: surrealdb
              command: ["/bin/sh", "-c", "kill -SIGSTOP 1"]
              onError: Fail
              timeout: 60s
        post:
          - exec:
              container: surrealdb
              command: ["/bin/sh", "-c", "kill -SIGCONT 1"]
              onError: Continue
              timeout: 30s
```

### 12.4 Hook Execution Ordering (v1.15+)

As of v1.15, related resources are grouped into **ItemBlocks**. Pre-hooks for ALL pods in a block
run before any backup snapshots are taken for that block, then post-hooks run after. This ensures
consistency for multi-pod workloads.

### 12.5 Restore Hooks

**Source**: https://velero.io/docs/v1.18/restore-hooks/

Restore hooks run after resources are recreated in the cluster.

**InitContainer hooks** inject init containers before app containers start:

```yaml
# Pod annotation:
init.hook.restore.velero.io/container-image: busybox:1.35
init.hook.restore.velero.io/container-name: restore-init
init.hook.restore.velero.io/command: '["/bin/sh", "-c", "surrealdb migrate --verify"]'
```

**Exec hooks** run in app containers after restore:

```yaml
post.hook.restore.velero.io/container: surrealdb
post.hook.restore.velero.io/command: '["/bin/sh", "-c", "until surreal is-ready; do sleep 2; done"]'
post.hook.restore.velero.io/wait-timeout: 5m
post.hook.restore.velero.io/exec-timeout: 60s
post.hook.restore.velero.io/on-error: Fail
post.hook.restore.velero.io/wait-for-ready: "true"
```

No two hooks for the same pod run in parallel; hooks across different pods may run concurrently.

---

## 13. Known Issues and Gotchas

**Source**: https://velero.io/docs/v1.18/troubleshooting/

### 13.1 FSB: Restic Deprecation

Restic is fully disabled for new backups in v1.17–1.18. Always use `--uploader-type kopia`. If you
have old Restic-based backups, restores still work in v1.18 but will stop working in v1.19.

### 13.2 FSB: Pod Must Be Running

FSB cannot back up orphaned PVC/PV pairs. A pod must be scheduled and running, with the PVC mounted,
at backup time. For the RocksDB pattern: the pod must stay running during backup (use SIGSTOP to
freeze, not scale-to-zero).

### 13.3 FSB: Common Encryption Key

Kopia repositories use a **static, shared encryption key** stored in the `velero-repo-credentials`
Secret. Anyone with access to the BSL bucket can decrypt backups. Restrict bucket access via S3
policy / JuiceFS access controls accordingly.

### 13.4 JuiceFS S3 Gateway: Checksum Compatibility

Some S3-compatible backends do not support all AWS checksum algorithms. If uploads fail with
checksum errors, set:

```yaml
config:
  checksumAlgorithm: ""
```

in the BackupStorageLocation config to disable checksums.

### 13.5 JuiceFS S3 Gateway: TLS

The gateway runs on HTTP (port 9000) without TLS. Always set `insecureSkipTLSVerify: "true"` and
`s3Url: http://...` (not `https://`). Velero auto-upgrades HTTP to HTTPS unless you use the
explicit `s3Url` config key — the config key overrides the upgrade.

### 13.6 S3 Signature Version Mismatch

If downloads fail with `SignatureDoesNotMatch`, the backend may be enforcing a different signature
algorithm. JuiceFS CE should default to SigV4 which is compatible. If issues occur, verify the
JuiceFS gateway version and that `s3ForcePathStyle=true` is set (without it, Velero uploads succeed
but downloads fail due to path/host mismatch).

### 13.7 Admission Webhook Interference

If restore creates resources that trigger admission webhooks (e.g., this operator's own validation
webhooks for `SurrealDbCluster`), the webhook may reject the resource with outdated values. Options:
- Temporarily disable the webhook during restore.
- Write a custom `RestoreItemAction` plugin to strip webhook-incompatible fields.
- Use `existingResourcePolicy: update` to patch rather than recreate.

### 13.8 Stuck InProgress Backups

Velero cannot resume interrupted backups. A backup stuck in `InProgress` (e.g., after a Velero pod
crash) has not uploaded data to storage and is safe to delete:

```bash
kubectl delete backup <name> -n velero
```

### 13.9 PV Restore in Different Namespace

When restoring to a different namespace via `namespaceMapping`, Velero automatically rewrites
`spec.claimRef.namespace` on PV objects. However, if you use `existingResourcePolicy: update` and
the PV already exists with the old namespace in `claimRef`, the patch may fail. In that case, delete
the old PV first or restore with a new PVC name.

### 13.10 Cluster-Scoped vs Namespace-Scoped Resources

When `includedNamespaces` is not `["*"]` (i.e., backing up specific namespaces), cluster-scoped
resources (PersistentVolumes, StorageClasses, ClusterRoles) are included **only if they are directly
referenced** by the included namespace resources. Set `includeClusterResources: true` to force
inclusion of all cluster-scoped resources regardless.

### 13.11 Label Selectors and PVs

`labelSelector` applies to Kubernetes objects (Deployments, Pods, ConfigMaps, etc.) but PVs and
PVCs are included based on namespace selection, not label matching. You cannot exclude a PVC from
backup via label selector alone — use `backup.velero.io/backup-volumes-excludes` annotation on the
pod or `excludedResources: [persistentvolumeclaims]` to skip all PVCs.

### 13.12 Backup of RocksDB: Single-Writer LOCK File

SurrealDB with RocksDB backend uses a single-writer LOCK file. During FSB, if the pod is running
and writing, there is a risk of capturing a mid-write state. The SIGSTOP freeze hook is essential
for crash-consistent backups. Always set `onError: Fail` on the pre-hook so a failed freeze aborts
the backup rather than capturing a potentially inconsistent state.

### 13.13 Plugin Compatibility Matrix

| Velero Version | AWS Plugin Version | Kubernetes Min |
|---------------|-------------------|---------------|
| v1.18 | v1.13.x | 1.28 |
| v1.17 | v1.12.x | 1.27 |
| v1.16 | v1.11.x | 1.26 |

Always match the plugin major+minor version to the Velero major+minor version.
Source: https://github.com/vmware-tanzu/velero-plugin-for-aws

### 13.14 Kopia Repository Ownership

Velero sets Kopia repository ownership to `default@default`. If you access the Kopia repository
directly via the Kopia CLI (e.g., for debugging), you may see ownership conflicts. Resolve with:

```bash
kopia maintenance set --owner=default@default
```

### 13.15 Multiple Concurrent Backups (v1.18+)

Velero v1.18 supports processing multiple backups concurrently. This is a significant change from
older versions where backups were serialized. If multiple operators trigger backups simultaneously
(e.g., multiple SurrealDB cluster namespaces), they may run in parallel and complete independently.

---

## Sources

- Velero Documentation v1.18: https://velero.io/docs/v1.18/
- How Velero Works: https://velero.io/docs/v1.18/how-velero-works/
- Backup API Type: https://velero.io/docs/v1.18/api-types/backup/
- Restore API Type: https://velero.io/docs/v1.18/api-types/restore/
- Schedule API Type: https://velero.io/docs/v1.18/api-types/schedule/
- BackupStorageLocation API Type: https://velero.io/docs/v1.18/api-types/backupstoragelocation/
- VolumeSnapshotLocation API Type: https://velero.io/docs/v1.18/api-types/volumesnapshotlocation/
- File System Backup: https://velero.io/docs/v1.18/file-system-backup/
- CSI Snapshots: https://velero.io/docs/v1.18/csi/
- CSI Snapshot Data Movement: https://velero.io/docs/v1.18/csi-snapshot-data-movement/
- Backup Hooks: https://velero.io/docs/v1.18/backup-hooks/
- Restore Hooks: https://velero.io/docs/v1.18/restore-hooks/
- Resource Filtering: https://velero.io/docs/v1.18/resource-filtering/
- Restore Reference: https://velero.io/docs/v1.18/restore-reference/
- Customize Installation: https://velero.io/docs/v1.18/customize-installation/
- RBAC: https://velero.io/docs/v1.18/rbac/
- Plugin Model: https://velero.io/docs/v1.18/custom-plugins/
- Troubleshooting: https://velero.io/docs/v1.18/troubleshooting/
- MinIO/S3-compatible setup: https://velero.io/docs/v1.18/contributions/minio/
- AWS Plugin (velero-plugin-for-aws): https://github.com/vmware-tanzu/velero-plugin-for-aws
- AWS Plugin BSL parameters: https://github.com/vmware-tanzu/velero-plugin-for-aws/blob/main/backupstoragelocation.md
