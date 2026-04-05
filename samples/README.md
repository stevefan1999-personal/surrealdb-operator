# SurrealDB Operator — Sample Applications

These samples demonstrate connecting to a SurrealDB instance managed by the operator.

## Prerequisites

1. **Deploy a SurrealDbCluster** using the operator:

   ```bash
   kubectl apply -f deploy/
   ```

   Or for local development with the kustomize overlay:

   ```bash
   kubectl apply -k deploy/overlays/local
   ```

2. **Port-forward the SurrealDB service** to localhost:

   ```bash
   kubectl port-forward svc/my-cluster-surrealdb 8000
   ```

   Keep this running in a separate terminal while using the samples.

---

## SurrealDb.Demo.Console

A console app that demonstrates full CRUD operations against SurrealDB:
- Signs in as root
- Selects namespace `demo` / database `demo`
- Creates two `Person` records
- Queries all persons
- Updates one person
- Deletes the other

### Run

```bash
dotnet run --project samples/SurrealDb.Demo.Console
```

Override the endpoint (default `http://localhost:8000`):

```bash
dotnet run --project samples/SurrealDb.Demo.Console -- http://localhost:8000
```

---

## SurrealDb.Demo.WebApi

An ASP.NET Minimal API exposing a Todo list backed by SurrealDB:

| Method | Path              | Description       |
|--------|-------------------|-------------------|
| GET    | /api/todos        | List all todos    |
| POST   | /api/todos        | Create a todo     |
| PUT    | /api/todos/{id}   | Update a todo     |
| DELETE | /api/todos/{id}   | Delete a todo     |

Swagger UI is available at `http://localhost:5000/swagger` when the app is running.

### Run

```bash
dotnet run --project samples/SurrealDb.Demo.WebApi
```

The connection string is read from `appsettings.json`:

```json
{
  "ConnectionStrings": {
    "SurrealDB": "Server=http://localhost:8000;Namespace=demo;Database=demo;Username=root;Password=root"
  }
}
```

Override it for a different cluster by setting an environment variable:

```bash
ConnectionStrings__SurrealDB="Server=http://my-host:8000;..." dotnet run --project samples/SurrealDb.Demo.WebApi
```
