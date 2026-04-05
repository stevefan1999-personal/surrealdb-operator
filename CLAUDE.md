# SurrealDB Operator

## Project Overview
A Kubernetes operator for managing SurrealDB clusters, built with KubeOps (.NET).
Manages SurrealDB deployment, TiKV storage backend, scaling, and automated VolSync backups.

## Tech Stack
- **.NET 10.0** with KubeOps 10.3.2
- **Solution format**: slnx (new XML-based)
- **Package management**: Central Package Management via Directory.Packages.props
- **Container publishing**: `dotnet publish` with EnableSdkContainerSupport (no Dockerfile)
- **Testing**: TUnit 1.0.0 + NSubstitute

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
  - **Important:** `[KubernetesEntity]` lives in `k8s.Models` (KubernetesClient.dll), NOT in `KubeOps.Abstractions` — every new entity file must have `using k8s.Models;` even if it uses no `V1*` types
- Controllers implement `IEntityController<T>` with `ReconcileAsync`/`DeletedAsync`
- All managed resources carry owner references for cascading delete
- Status uses Kubernetes-standard conditions (Ready, Progressing, Degraded)
- 2-space indentation, functional style, no dead code
- Commit each discrete unit of work individually

## Build & Test
```bash
just restore      # dotnet restore
just build        # dotnet build
just test-unit    # CRD validation tests
just test         # all tests (unit + integration, requires k0s)
just gen-crds     # regenerate deploy/crds/surrealdbcluster-crd.yaml via KubeOps CLI
just publish <tag> # build + push single-arch container image
```

CRD generation workflow: `just gen-crds` runs `dotnet tool restore`, invokes `dotnet kubeops generate crds`, copies the result to `deploy/crds/surrealdbcluster-crd.yaml`, and removes the temp `generated/` directory. Re-run whenever `SurrealDbCluster.cs` schema fields change.

## Code Quality (SonarQube)
```bash
just sonar-deploy           # deploy SonarQube to k0s via Helm
just sonar                  # full pipeline: restore → sonar-start → build → test → sonar-end
just sonar-start            # begin SonarScanner analysis (set SONAR_HOST_URL + SONAR_TOKEN first)
just sonar-end              # finish and upload analysis results
```

SonarQube runs locally on k0s. Set environment variables before analysis:
```bash
export SONAR_HOST_URL=http://localhost:9000    # or NodePort assigned by k0s
export SONAR_TOKEN=<token-from-sonarqube-ui>
```

The `dotnet-sonarscanner` tool (v11.2.1) is registered in `.config/dotnet-tools.json` and installed
via `dotnet tool restore`. See `docs/research/09-code-quality-sonarqube.md` for quality gates,
rule configuration, and SonarLint IDE setup.

## Key Dependencies
- KubeOps.Operator — reconciliation engine
- KubeOps.Abstractions — CRD attributes and base classes
- KubeOps.Generator — Roslyn source generators for CRD/RBAC
- KubeOps.KubernetesClient — enhanced K8s API client

## Architecture
See [ARCHITECTURE.md](ARCHITECTURE.md) and [DESIGN.md](DESIGN.md).
