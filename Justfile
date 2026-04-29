# SurrealDB Operator - https://github.com/stevefan1999-personal/surrealdb-operator

default:
    @just --list

# Restore NuGet packages
restore:
    dotnet restore SurrealDb.Operator.slnx

# Build the operator
build:
    dotnet build SurrealDb.Operator.slnx

# Run code formatting/analyzer lint checks
lint:
    dotnet format SurrealDb.Operator.slnx --verify-no-changes --no-restore --verbosity minimal

# Run CRD validation tests only
test-crd-unit:
    dotnet run --project SurrealDb.Operator.Crd.Tests/SurrealDb.Operator.Crd.Tests.csproj

# Run operator unit tests only (excludes tests under the Integration namespace)
test-operator-unit:
    dotnet run --project SurrealDb.Operator.Tests/SurrealDb.Operator.Tests.csproj -- \
        --treenode-filter "/*/SurrealDb.Operator.Tests/*/*" \
        --minimum-expected-tests 1

# Run all unit tests
test-unit: test-crd-unit test-operator-unit

# Run operator integration tests against the active kubectl context
test-integration:
    dotnet run --project SurrealDb.Operator.Tests/SurrealDb.Operator.Tests.csproj -- \
        --treenode-filter "/*/SurrealDb.Operator.Tests.Integration/(AutoGenSecretIntegrationTests|BackupIntegrationTests|PvcIntegrationTests|RocksDbBackendTests|SurrealDbClusterIntegrationTests|TikvBackendTests|TlsIntegrationTests)/*" \
        --minimum-expected-tests 1 \
        --maximum-parallel-tests 1 \
        --timeout 30m

# Run backup/restore end-to-end tests against the active kubectl context
test-e2e:
    dotnet run --project SurrealDb.Operator.Tests/SurrealDb.Operator.Tests.csproj -- \
        --treenode-filter "/*/SurrealDb.Operator.Tests.Integration/BackupE2ETests/*" \
        --minimum-expected-tests 1 \
        --maximum-parallel-tests 1 \
        --timeout 60m

# Backward-compatible alias for the old integration recipe name
test-operator: test-integration

# Run all tests (unit + integration + e2e)
test: test-unit test-integration test-e2e

# Run the operator locally against the active kubectl context
run:
    dotnet run --project SurrealDb.Operator/SurrealDb.Operator.csproj

_velero-cli:
    #!/usr/bin/env bash
    set -euo pipefail
    if ! command -v velero >/dev/null 2>&1; then
      echo "Velero CLI not found. Installing v1.18.0 → ~/.local/bin"
      mkdir -p "$HOME/.local/bin"
      curl -sLo /tmp/velero.tar.gz "https://github.com/vmware-tanzu/velero/releases/download/v1.18.0/velero-v1.18.0-linux-amd64.tar.gz"
      tar xzf /tmp/velero.tar.gz -C /tmp
      cp /tmp/velero-v1.18.0-linux-amd64/velero "$HOME/.local/bin/"
      chmod +x "$HOME/.local/bin/velero"
    fi

# Install only Velero CRDs for controller integration tests
velero-crds: _velero-cli
    kubectl create namespace velero --dry-run=client -o yaml | kubectl apply -f -
    velero install --crds-only --dry-run -o yaml | kubectl apply --server-side -f -

# Install Velero v1.18 against the JuiceFS S3 gateway with the node-agent kubelet root
velero-install kubelet_root="/var/lib/k0s/kubelet": _velero-cli
    #!/usr/bin/env bash
    set -euo pipefail
    cat > /tmp/credentials-velero <<EOF
    [default]
    aws_access_key_id = admin
    aws_secret_access_key = 12345678
    EOF
    velero install \
      --provider aws \
      --plugins velero/velero-plugin-for-aws:v1.14.0 \
      --bucket myjfs --prefix velero \
      --secret-file /tmp/credentials-velero \
      --use-volume-snapshots=false \
      --backup-location-config region=minio,s3ForcePathStyle=true,s3Url=http://juicefs-s3-gateway.juicefs:9000 \
      --use-node-agent --uploader-type=kopia \
      --kubelet-root-dir "{{kubelet_root}}" \
      --privileged-node-agent \
      --wait
    kubectl -n velero create secret generic juicefs-velero-creds \
      --from-file=cloud=/tmp/credentials-velero \
      --dry-run=client -o yaml | kubectl apply -f -
    kubectl -n velero rollout status ds/node-agent --timeout=3m
    velero backup-location get

# Uninstall Velero (CRDs + namespace + ClusterRoleBinding)
velero-uninstall:
    velero uninstall --force

# Generate CRD YAML via KubeOps CLI; keeps only our CRDs, discards external stubs
gen-crds:
    dotnet tool restore
    dotnet kubeops generate op surrealdb-operator \
        SurrealDb.Operator/SurrealDb.Operator.csproj \
        --out deploy/crds/generated/
    cp deploy/crds/generated/surrealdbclusters_surrealdb_io.yaml deploy/crds/surrealdbcluster-crd.yaml
    cp deploy/crds/generated/backupdestinations_surrealdb_io.yaml deploy/crds/backup-destination-crd.yaml
    cp deploy/crds/generated/backups_surrealdb_io.yaml deploy/crds/backup-crd.yaml
    cp deploy/crds/generated/backupschedules_surrealdb_io.yaml deploy/crds/backup-schedule-crd.yaml
    cp deploy/crds/generated/restores_surrealdb_io.yaml deploy/crds/restore-crd.yaml
    rm -rf deploy/crds/generated/

# Publish operator container image for a single arch (amd64)
publish tag:
    PATH="$HOME/.dotnet/tools:$PATH" dotnet publish SurrealDb.Operator/SurrealDb.Operator.csproj \
        -c Release -r linux-musl-x64 \
        /t:PublishContainer \
        /p:ContainerImageTag={{tag}}

# Publish multi-arch operator image (amd64 + arm64 manifest)
publish-multiarch tag:
    #!/usr/bin/env bash
    set -euo pipefail
    export PATH="$HOME/.dotnet/tools:$PATH"
    REPO="ghcr.io/stevefan1999-personal/surrealdb-operator"
    echo "Publishing amd64..."
    dotnet publish SurrealDb.Operator/SurrealDb.Operator.csproj \
        -c Release -r linux-musl-x64 \
        /t:PublishContainer \
        /p:ContainerImageTag={{tag}}-amd64
    echo "Publishing arm64..."
    dotnet publish SurrealDb.Operator/SurrealDb.Operator.csproj \
        -c Release -r linux-musl-arm64 \
        /t:PublishContainer \
        /p:ContainerImageTag={{tag}}-arm64
    echo "Creating multi-arch manifest..."
    docker manifest create "$REPO:{{tag}}" \
        "$REPO:{{tag}}-amd64" \
        "$REPO:{{tag}}-arm64"
    docker manifest push "$REPO:{{tag}}"
    echo "Published multi-arch image: $REPO:{{tag}}"

# Apply CRD manifests to the cluster
deploy-crds:
    kubectl apply -f deploy/crds/

# Create or update the GHCR image pull secret from the local Docker config
ghcr-pull-secret namespace="surrealdb-operator-system" name="ghcr-creds":
    kubectl create secret generic {{name}} \
        --namespace {{namespace}} \
        --from-file=.dockerconfigjson="$HOME/.docker/config.json" \
        --type=kubernetes.io/dockerconfigjson \
        --dry-run=client -o yaml | kubectl apply -f -

# Deploy operator via kustomize base
deploy:
    kubectl apply -k deploy/kustomize/base/

# Deploy operator via local overlay (for local development)
deploy-local:
    kubectl apply -k deploy/kustomize/overlays/local/

# ── Code quality (SonarQube) ──────────────────────────────────────────────────

# Deploy SonarQube to k0s via Helm
sonar-deploy:
    helm repo add sonarqube https://SonarSource.github.io/helm-chart-sonarqube
    helm repo update
    helm upgrade --install sonarqube sonarqube/sonarqube \
        -n sonarqube --create-namespace \
        --set service.type=NodePort \
        --wait --timeout 10m

# Begin SonarScanner analysis (run before build)
# SONAR_HOST_URL and SONAR_TOKEN must be set in the environment
sonar-start:
    #!/usr/bin/env bash
    set -euo pipefail
    dotnet sonarscanner begin \
        /k:"${SONAR_PROJECT_KEY:-surrealdb-operator}" \
        /d:sonar.host.url="${SONAR_HOST_URL:-http://localhost:30900}" \
        /d:sonar.token="${SONAR_TOKEN}" \
        /d:sonar.cs.opencover.reportsPaths="**/coverage.opencover.xml" \
        /d:sonar.coverage.exclusions="**/*Tests*/**,**/obj/**,**/External/**,**/samples/**" \
        /d:sonar.exclusions="**/obj/**,**/bin/**" \
        /d:sonar.qualitygate.wait=true \
        /d:sonar.qualitygate.timeout="${SONAR_QUALITY_GATE_TIMEOUT:-600}"

# Finish SonarScanner analysis and upload results
sonar-end:
    dotnet sonarscanner end /d:sonar.token="${SONAR_TOKEN}"

# Full SonarQube pipeline: begin → build → test → end
sonar:
    #!/usr/bin/env bash
    set -euo pipefail
    just restore
    dotnet tool restore
    just lint
    just sonar-start
    just build
    just test-unit
    just sonar-end

# ── Build artifacts ────────────────────────────────────────────────────────────

# Clean build artifacts
clean:
    dotnet clean SurrealDb.Operator.slnx

# Run the demo console app locally
demo endpoint="http://localhost:8000" username="root" password="root":
    dotnet run --project samples/SurrealDb.Demo.Console/SurrealDb.Demo.Console.csproj \
        -- {{endpoint}} {{username}} {{password}}

# Publish demo console container image
publish-demo-console tag:
    dotnet publish samples/SurrealDb.Demo.Console/SurrealDb.Demo.Console.csproj \
        -c Release /t:PublishContainer /p:ContainerImageTag={{tag}}

# Publish demo web API container image
publish-demo-webapi tag:
    dotnet publish samples/SurrealDb.Demo.WebApi/SurrealDb.Demo.WebApi.csproj \
        -c Release /t:PublishContainer /p:ContainerImageTag={{tag}}

# Publish all container images (operator + samples)
publish-all tag: (publish tag) (publish-demo-console tag) (publish-demo-webapi tag)

# Deploy sample SurrealDbCluster + demo apps to the cluster
deploy-samples:
    kubectl apply -k samples/deploy/

# Remove sample resources from the cluster
undeploy-samples:
    kubectl delete -k samples/deploy/ --ignore-not-found
