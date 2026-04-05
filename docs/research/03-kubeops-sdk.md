# KubeOps (.NET Operator SDK) Research

## Package Structure
| Package | Purpose |
|---------|---------|
| KubeOps.Abstractions | Interfaces, attributes (`[KubernetesEntity]`), base classes |
| KubeOps.Operator | Reconciliation engine, change detection, lifecycle management |
| KubeOps.Operator.Web | ASP.NET Core webhooks (admission, conversion) |
| KubeOps.KubernetesClient | Enhanced K8s API client with convenience methods |
| KubeOps.Generator | Roslyn source generators for CRDs, RBAC, controller registration |
| KubeOps.Transpiler | .NET types → K8s YAML (CRDs, RBAC rules) |
| KubeOps.Cli | Global tool for scaffolding, CRD generation |

## CRD Definition Pattern
```csharp
[KubernetesEntity(Group = "surrealdb.io", ApiVersion = "v1alpha1", Kind = "SurrealDbCluster")]
[EntityScope(EntityScope.Namespaced)]
public partial class SurrealDbCluster : CustomKubernetesEntity<SurrealDbClusterSpec, SurrealDbClusterStatus>
{
    // Spec and Status as nested classes or separate types
}
```

## Controller Pattern
```csharp
[EntityRbac(typeof(SurrealDbCluster), Verbs = RbacVerb.All)]
public class SurrealDbClusterController(
    IKubernetesClient client,
    ILogger<SurrealDbClusterController> logger
) : IEntityController<SurrealDbCluster>
{
    public async Task<ReconciliationResult<SurrealDbCluster>> ReconcileAsync(
        SurrealDbCluster entity, CancellationToken ct)
    {
        // Reconcile logic: ensure StatefulSets, Services, ConfigMaps match spec
        return ReconciliationResult<SurrealDbCluster>.Success(entity, TimeSpan.FromMinutes(5));
    }

    public Task<ReconciliationResult<SurrealDbCluster>> DeletedAsync(
        SurrealDbCluster entity, CancellationToken ct)
    {
        // Cleanup logic
        return Task.FromResult(ReconciliationResult<SurrealDbCluster>.Success(entity));
    }
}
```

## Operator Setup (Program.cs)
```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services
    .AddKubernetesOperator()
    .RegisterComponents(); // Source-generated registration
using var host = builder.Build();
await host.RunAsync();
```

## Key Features
- **Leader election**: Built-in, configurable via `OperatorSettings`
- **Finalizers**: `IEntityFinalizer<T>` for cleanup before deletion
- **Source generators**: Auto-generate CRD manifests, RBAC rules, controller registration
- **Requeue**: `ReconciliationResult.Success(entity, TimeSpan)` for periodic re-reconciliation
- **Container publishing**: `EnableSdkContainerSupport` in csproj — no Dockerfile needed

## Version: KubeOps 10.3.2 (used in mckube reference)
## Target: .NET 10.0

## Sources
- https://github.com/dotnet/dotnet-operator-sdk
- Reference: /home/steve/git/github.com/stevefan1999-personal/mckube/
- Reference: /home/steve/git/github.com/stevefan1999-personal/AgonesLoadBalancerWatcher/
