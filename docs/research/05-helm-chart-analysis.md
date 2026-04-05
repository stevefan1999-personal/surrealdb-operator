# SurrealDB Helm Chart Analysis

## Chart: surrealdb/surrealdb (v0.4.0)

### Feature Map (what our operator must support)

| Helm Value | Type | Default | Operator CRD Field |
|------------|------|---------|-------------------|
| replicaCount | int | 1 | spec.replicas |
| image.repository | string | surrealdb/surrealdb | spec.image.repository |
| image.tag | string | appVersion | spec.image.tag |
| image.pullPolicy | string | IfNotPresent | spec.image.pullPolicy |
| imagePullSecrets | []string | [] | spec.imagePullSecrets |
| surrealdb.path | string | memory | spec.storage.backend (tikv://..., memory, file://...) |
| surrealdb.log | string | info | spec.logging.level |
| surrealdb.port | int | 8000 | spec.port |
| surrealdb.unauthenticated | bool | false | spec.auth.unauthenticated |
| service.type | string | ClusterIP | spec.service.type |
| service.port | int | 8000 | spec.service.port |
| ingress.enabled | bool | false | spec.ingress.enabled |
| ingress.className | string | "" | spec.ingress.className |
| ingress.hosts | []obj | [] | spec.ingress.hosts |
| ingress.tls | []obj | [] | spec.ingress.tls |
| persistence.enabled | bool | false | spec.storage.persistence.enabled |
| persistence.storageClassName | string | "" | spec.storage.persistence.storageClassName |
| persistence.accessModes | []string | [RWO] | spec.storage.persistence.accessModes |
| persistence.size | string | 10Gi | spec.storage.persistence.size |
| persistence.mountPath | string | /data | (fixed) |
| resources | obj | {} | spec.resources |
| horizontalPodAutoscaler | obj | {} | spec.autoscaling |
| nodeSelector | map | {} | spec.nodeSelector |
| tolerations | []obj | [] | spec.tolerations |
| affinity | obj | {} | spec.affinity |
| podAnnotations | map | {} | spec.podAnnotations |
| podSecurityContext | obj | {} | spec.podSecurityContext |
| securityContext | obj | {} | spec.securityContext |
| serviceAccount.create | bool | true | spec.serviceAccount.create |
| serviceAccount.name | string | "" | spec.serviceAccount.name |
| initContainers | []obj | [] | spec.initContainers |
| extraContainers | []obj | [] | spec.extraContainers |
| volumes | []obj | [] | spec.extraVolumes |
| volumeMounts | []obj | [] | spec.extraVolumeMounts |
| podExtraEnv | []obj | [] | spec.extraEnv |
| strategy | obj | {} | spec.updateStrategy |

### Key Observations
1. Helm chart is deployment-focused — no TiKV management, no backup, no scaling logic
2. Our operator adds value by: managing TiKV lifecycle, automated backups, scaling coordination
3. The `surrealdb.path` field is critical — determines whether we need TiKV or just local storage
4. HPA support exists in chart; our operator should support both manual and auto scaling

## Sources
- https://github.com/surrealdb/helm-charts (v0.4.0, Sep 2025)
