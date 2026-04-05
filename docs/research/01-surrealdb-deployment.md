# SurrealDB Deployment Research

## Architecture Overview

SurrealDB operates in two storage modes relevant to Kubernetes:
1. **Memory/File**: Single-node, data stored in memory or on local disk
2. **TiKV-backed**: Distributed, stateless SurrealDB nodes connecting to TiKV cluster via `tikv://pd-host:2379`

For production clusters, TiKV is the recommended backend. SurrealDB becomes stateless — all state lives in TiKV.

## Components

### SurrealDB Server
- **Port**: 8000 (HTTP/WebSocket API)
- **Storage backend**: Configured via CLI arg or env (`tikv://tikv-cluster-pd:2379`)
- **Auth**: Root user/pass set via startup args, then managed via `DEFINE USER` statements
- **Replicas**: Horizontally scalable when using TiKV (stateless)

### TiKV Cluster (managed by TiDB Operator)
- **PD (Placement Driver)**: Cluster coordinator, port 2379. Typically 3 replicas.
- **TiKV**: Distributed key-value storage nodes. Typically 3+ replicas with persistent volumes.
- **TiDB Operator**: Manages TiKV lifecycle via `TidbCluster` CRD.

## Deployment Flow
1. Install TiDB Operator (Helm: `pingcap/tidb-operator`)
2. Create TikvCluster CR (PD replicas: 3, TiKV replicas: 3, each with 1Gi+ storage)
3. Deploy SurrealDB Deployment pointing to `tikv://tikv-cluster-pd:2379`
4. Expose via Service (ClusterIP) + optional Ingress

## Security
- Initial root credentials set via startup args, should be removed post-bootstrap
- Database-level auth: `DEFINE USER ... ON DATABASE PASSWORD '...'`
- TLS supported for ingress

## Sources
- https://www.linode.com/docs/guides/deploy-surrealdb-cluster/
- https://surrealdb.com/docs/surrealdb/deployment/kubernetes
