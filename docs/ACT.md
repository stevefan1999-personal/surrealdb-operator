# Local CI with act

This repository includes `.actrc` defaults for running the GitHub Actions CI workflow locally with [act](https://nektosact.com/).

## Prerequisites

- Docker or a Docker-compatible runtime usable by act.
- `act` installed locally.
- A reachable Kubernetes cluster for `integration-tests` and `e2e-tests` jobs. The workflow creates k3s on GitHub-hosted runners, but under act it reuses a local cluster because nested k3s startup is unreliable inside act job containers.

## Prepare kubeconfig for cluster-backed jobs

Create an untracked kubeconfig that act mounts into the job container:

```bash
mkdir -p .act
KUBECONFIG=/path/to/local/cluster/kubeconfig kubectl config view --raw --flatten > .act/kubeconfig
```

If your kubeconfig points at `127.0.0.1`, keep act on its default host network. If Docker Desktop or another non-Linux Docker setup cannot reach the host API server at that address, rewrite the kubeconfig server URL to a host address reachable from containers.

The integration/e2e workflow installs or reuses the `local-path` StorageClass, then installs cert-manager and TiDB Operator. The e2e job also deploys JuiceFS and Velero.

## Common commands

```bash
# Fast local verification: lint, build, unit tests
act pull_request -j unit-and-lint

# Integration tests against the kubeconfig in .act/kubeconfig
act workflow_dispatch -j integration-tests

# Backup/restore e2e tests against the kubeconfig in .act/kubeconfig
act workflow_dispatch -j e2e-tests
```

The e2e job auto-detects the kubelet root by launching a short-lived privileged probe pod that mounts the Kubernetes node root. If your local cluster blocks that probe, set `VELERO_KUBELET_ROOT` to the node's kubelet root and `VELERO_KUBELET_ROOT_TRUST=true` when running act.

## SonarQube

GitHub Actions starts a disposable local SonarQube container when repository
secrets are not configured, then waits for the quality gate. Under act, the job
is skipped unless you provide SonarQube credentials, because starting Docker
inside the act job container is environment-specific:

```bash
act workflow_dispatch -j sonarqube \
  -s SONAR_HOST_URL=http://host.docker.internal:30900 \
  -s SONAR_TOKEN=your-token \
  --var SONAR_PROJECT_KEY=surrealdb-operator
```

Use a SonarQube URL reachable from the act job container. On Linux with act's default host network, a localhost URL may work; on Docker Desktop, `host.docker.internal` is usually safer.
