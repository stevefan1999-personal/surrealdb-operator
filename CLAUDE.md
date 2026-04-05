# SurrealDB Operator

## Project Overview
A Kubernetes operator for managing SurrealDB clusters, built with KubeOps (.NET).
Manages SurrealDB deployment, TiKV storage backend, scaling, and automated VolSync backups.

## Tech Stack
- **.NET 10.0** with KubeOps 10.3.2
- **Solution format**: slnx (new XML-based)
- **Package management**: Central Package Management via Directory.Packages.props
- **Container publishing**: `dotnet publish` with EnableSdkContainerSupport (no Dockerfile)
- **Testing**: xunit + FluentAssertions + NSubstitute

## Project Structure
```
SurrealDb.Operator.Crd/    → CRD entity definitions (class library)
SurrealDb.Operator/         → Operator binary (controllers, finalizers, Program.cs)
SurrealDb.Operator.Tests/   → Unit + integration tests for operator
SurrealDb.Operator.Crd.Tests/ → CRD validation tests
deploy/                     → Kubernetes manifests (kustomize)
docs/research/             → Research findings
```

## Conventions
- Follow KubeOps patterns from mckube reference project
- CRDs use `[KubernetesEntity]` attribute with group `surrealdb.io`, apiVersion `v1alpha1`
- Controllers implement `IEntityController<T>` with `ReconcileAsync`/`DeletedAsync`
- All managed resources carry owner references for cascading delete
- Status uses Kubernetes-standard conditions (Ready, Progressing, Degraded)
- 2-space indentation, functional style, no dead code
- Commit each discrete unit of work individually

## Build & Test
```bash
dotnet restore SurrealDb.Operator.slnx
dotnet build SurrealDb.Operator.slnx
dotnet test SurrealDb.Operator.slnx
dotnet publish SurrealDb.Operator/SurrealDb.Operator.csproj
```

## Key Dependencies
- KubeOps.Operator — reconciliation engine
- KubeOps.Abstractions — CRD attributes and base classes
- KubeOps.Generator — Roslyn source generators for CRD/RBAC
- KubeOps.KubernetesClient — enhanced K8s API client

## Architecture
See [ARCHITECTURE.md](ARCHITECTURE.md) and [DESIGN.md](DESIGN.md).
