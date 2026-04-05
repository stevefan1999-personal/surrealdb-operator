# Architecture

## Overview

The SurrealDB Operator is a Kubernetes operator built with [KubeOps](https://github.com/dotnet/dotnet-operator-sdk) (.NET) that manages the full lifecycle of SurrealDB clusters on Kubernetes. It coordinates SurrealDB deployment, TiKV storage backend provisioning, scaling, and automated backups via VolSync.

## Component Diagram

```
┌─────────────────────────────────────────────────────────┐
│                   Kubernetes Cluster                     │
│                                                         │
│  ┌──────────────────────┐   ┌────────────────────────┐  │
│  │  SurrealDB Operator  │   │   TiDB Operator (ext)  │  │
│  │  ┌────────────────┐  │   │   Manages TiKV/PD      │  │
│  │  │ Cluster Ctrl   │──┼───┤   StatefulSets         │  │
│  │  ├────────────────┤  │   └────────────────────────┘  │
│  │  │ Scaling Ctrl   │  │                               │
│  │  ├────────────────┤  │   ┌────────────────────────┐  │
│  │  │ Backup Ctrl    │──┼───┤   VolSync (ext)        │  │
│  │  └────────────────┘  │   │   ReplicationSource    │  │
│  └──────────────────────┘   └────────────────────────┘  │
│                                                         │
│  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐  │
│  │ SurrealDB    │  │ SurrealDB    │  │ SurrealDB    │  │
│  │ Pod (n=3)    │  │ Pod          │  │ Pod          │  │
│  └──────┬───────┘  └──────┬───────┘  └──────┬───────┘  │
│         └──────────────────┼──────────────────┘         │
│                            │ tikv://pd:2379             │
│  ┌──────────────┐  ┌──────┴───────┐  ┌──────────────┐  │
│  │ PD           │  │ TiKV         │  │ TiKV         │  │
│  │ StatefulSet  │  │ StatefulSet  │  │ StatefulSet  │  │
│  │ (n=3)        │  │ (n=3)        │  │              │  │
│  └──────────────┘  └──────────────┘  └──────────────┘  │
└─────────────────────────────────────────────────────────┘
```

## CRD Hierarchy

Inspired by TiDB Operator's three-tier design:

```
SurrealDbCluster (root CR)
├── spec.surrealdb.*     → SurrealDB Deployment + Service
├── spec.tikv.*          → TikvCluster CR (managed by TiDB Operator)
├── spec.backup.*        → VolSync ReplicationSource
└── status               → Aggregate health of all components
```

## Reconciliation Flow

```
SurrealDbCluster CR created/updated
        │
        ▼
┌───────────────────────┐
│ SurrealDbCluster      │
│ Controller            │
│                       │
│ 1. Validate spec      │
│ 2. Reconcile TiKV     │──► Create/update TikvCluster CR
│ 3. Wait for TiKV ready│    (TiDB Operator handles the rest)
│ 4. Reconcile SurrealDB│──► Create/update Deployment + Service
│ 5. Reconcile Ingress  │──► Create/update Ingress (if enabled)
│ 6. Reconcile Backup   │──► Create/update VolSync ReplicationSource
│ 7. Update status      │
│ 8. Requeue (5min)     │
└───────────────────────┘
```

## Project Structure

```
SurrealDb.Operator.slnx          # Solution (new slnx format)
Directory.Build.props             # Shared build properties
Directory.Packages.props          # Central package management
SurrealDb.Operator.Crd/          # CRD entity definitions (class library)
SurrealDb.Operator/              # Operator binary (controllers, finalizers)
SurrealDb.Operator.Tests/        # Unit tests
SurrealDb.Operator.Crd.Tests/    # CRD validation tests
deploy/                          # Kubernetes manifests (kustomize)
docs/                            # Research, architecture, design docs
.github/workflows/               # CI/CD (GitHub Actions)
```

## External Dependencies

| Component | Role | Required? |
|-----------|------|-----------|
| TiDB Operator | Manages TiKV/PD lifecycle | Yes (for tikv backend) |
| VolSync | PVC backup via Restic | Optional (for backup feature) |
| cert-manager | TLS certificates | Optional (for webhooks) |

## Design Decisions

See [DESIGN.md](DESIGN.md) for detailed design decisions and trade-offs.
See [docs/research/](docs/research/) for research findings informing these decisions.
