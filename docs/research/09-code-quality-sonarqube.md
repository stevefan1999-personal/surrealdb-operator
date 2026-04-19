# Code Quality: SonarQube Integration Research

## Overview

SonarQube provides static code analysis, code smell detection, security hotspot scanning, and
coverage-based quality gates. This document covers the setup chosen for the surrealdb-operator
project.

---

## SonarScanner for .NET — Three-Phase Model

SonarScanner for .NET integrates into the MSBuild pipeline:

```
dotnet sonarscanner begin /k:"project-key" /d:sonar.token="..."   # Phase 1: configure
dotnet build                                                        # Phase 2: instrument
dotnet sonarscanner end   /d:sonar.token="..."                     # Phase 3: upload
```

During `begin`, the scanner configures Roslyn analyzers to emit analysis data alongside
compilation outputs. During `end`, all collected data (issues, metrics, coverage) is uploaded
to the SonarQube server.

**Tool:** `dotnet-sonarscanner` NuGet local tool, version 11.2.1.
Installed via `dotnet tool restore` alongside `kubeops.cli`.

---

## Deploying SonarQube to k0s

```bash
helm repo add sonarqube https://SonarSource.github.io/helm-chart-sonarqube
helm repo update
helm upgrade --install sonarqube sonarqube/sonarqube \
    -n sonarqube --create-namespace \
    --set service.type=NodePort \
    --wait --timeout 10m
```

Default credentials: `admin` / `admin` (change immediately on first login).

Access via port-forward:
```bash
kubectl port-forward -n sonarqube svc/sonarqube-sonarqube 9000:9000
```

Or via NodePort (assigned by k0s, typically 30000+):
```bash
kubectl get svc -n sonarqube sonarqube-sonarqube -o jsonpath='{.spec.ports[0].nodePort}'
```

Set `SONAR_HOST_URL` and `SONAR_TOKEN` before running analysis:
```bash
export SONAR_HOST_URL=http://localhost:9000
export SONAR_TOKEN=$(sonarqube-token-from-ui)
just sonar
```

---

## Quality Gates

Recommended gate configuration (set in SonarQube UI under Quality Gates):

| Metric | Threshold |
|---|---|
| New Bugs | 0 |
| New Vulnerabilities | 0 |
| New Security Hotspots Reviewed | 100% |
| New Code Coverage | ≥ 60% |
| New Duplicated Lines % | ≤ 3% |
| New Code Smells (blocker/critical) | 0 |

Apply to project `surrealdb-operator` via the UI or via the API:
```bash
curl -u admin:admin -X POST "$SONAR_HOST_URL/api/qualitygates/select?projectKey=surrealdb-operator&gateId=<id>"
```

---

## Rules for AI Slop Detection

The following rules specifically catch common AI-generated code anti-patterns:

| Rule Key | Issue | Category |
|---|---|---|
| `csharpsquid:S3776` | Cognitive complexity > 15 | Code Smell |
| `csharpsquid:S1192` | String literals used 3+ times | Code Smell |
| `csharpsquid:S4144` | Methods with identical implementations | Code Smell |
| `csharpsquid:S1172` | Unused method parameters | Code Smell |
| `csharpsquid:S1481` | Unused local variables | Code Smell |
| `csharpsquid:S2325` | Methods that could be static | Code Smell |
| `csharpsquid:S1135` | TODO comments left in code | Code Smell |
| `csharpsquid:S4136` | Method overloads out of order | Code Smell |
| `csharpsquid:S3925` | ISerializable pattern incomplete | Bug |
| `csharpsquid:S2259` | Null dereference | Bug |
| `csharpsquid:S2583` | Always true/false conditions | Bug |

Enable these in the SonarQube Quality Profile for C# (`Sonar way` or a custom profile).

---

## Coverage Configuration

SonarQube reads OpenCover format XML. Generate with:
```bash
dotnet test --collect:"XPlat Code Coverage" \
    --results-directory ./coverage \
    -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=opencover
```

The scanner picks up coverage via:
```
/d:sonar.cs.opencover.reportsPaths="**/coverage.opencover.xml"
```

Coverage exclusions:
- `**/*Tests*/**` — test projects themselves
- `**/obj/**` — generated MSBuild artifacts
- `**/External/**` — third-party CRD stubs (TiDB Operator v2, Velero, cert-manager)
- `**/samples/**` — demo apps

---

## SonarLint (IDE Integration)

For real-time feedback during development:

- **VS Code / Cursor / Windsurf:** Install [SonarLint extension](https://marketplace.visualstudio.com/items?itemName=SonarSource.sonarlint-vscode)
- **JetBrains Rider:** Built-in SonarLint plugin under Settings → Plugins → SonarLint
- **Connected mode:** Link the IDE plugin to the running SonarQube server to share the project quality profile

Connected mode configuration (VS Code settings.json):
```json
{
  "sonarlint.connectedMode.connections.sonarqube": [
    {
      "serverUrl": "http://localhost:9000",
      "token": "<your-token>"
    }
  ],
  "sonarlint.connectedMode.project": {
    "connectionId": "local-sonarqube",
    "projectKey": "surrealdb-operator"
  }
}
```

---

## CI Integration (GitHub Actions)

Optional SonarScanner step added to release workflow:
```yaml
- name: SonarQube Analysis
  if: env.SONAR_TOKEN != ''
  env:
    SONAR_TOKEN: ${{ secrets.SONAR_TOKEN }}
    SONAR_HOST_URL: ${{ secrets.SONAR_HOST_URL }}
  run: just sonar
```

Requires `SONAR_TOKEN` and `SONAR_HOST_URL` to be set as GitHub repository secrets.
The `if: env.SONAR_TOKEN != ''` guard makes the step optional — CI still passes when
the secrets are absent (e.g., forks, pre-release branches).

---

## Sources

- SonarQube Helm chart: https://github.com/SonarSource/helm-chart-sonarqube
- SonarScanner for .NET: https://docs.sonarsource.com/sonarqube/latest/analyzing-source-code/scanners/dotnet/
- SonarLint: https://www.sonarsource.com/products/sonarlint/
- OpenCover integration: https://docs.sonarsource.com/sonarqube/latest/analyzing-source-code/test-coverage/dotnet-test-coverage/
