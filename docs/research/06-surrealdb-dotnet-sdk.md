# SurrealDB .NET SDK Research

## Package: SurrealDb.Net

### Connection Protocols
- HTTP: `http://host:8000`
- HTTPS: `https://host:8000`
- WebSocket: `ws://host:8000/rpc`
- WebSocket Secure: `wss://host:8000/rpc`

### Connection String Format
```
Server=http://127.0.0.1:8000;Namespace=test;Database=test;Username=root;Password=root
```

### DI Registration
```csharp
services.AddSurreal(configuration.GetConnectionString("SurrealDB"));
// Or with options builder:
var options = SurrealDbOptions.Create()
    .WithEndpoint("http://127.0.0.1:8000")
    .WithNamespace("test")
    .WithDatabase("test")
    .WithUsername("root")
    .WithPassword("root")
    .Build();
services.AddSurreal(options);
```

### Keyed Services (multiple instances)
```csharp
services.AddSurreal(config.GetConnectionString("SurrealDB.Main"));
services.AddKeyedSurreal("backup", config.GetConnectionString("SurrealDB.Backup"));
```

### Use in Operator
- Health checks: Connect to SurrealDB instance and verify connectivity
- Integration tests: Use SDK to verify data persistence across pod restarts
- Status probes: Query SurrealDB info endpoint for cluster health

### Supported .NET Versions
- .NET Standard 2.1, .NET 8, .NET 9, .NET 10

## Sources
- https://github.com/surrealdb/surrealdb.net
- https://surrealdb.com/docs/integration/libraries/dotnet
