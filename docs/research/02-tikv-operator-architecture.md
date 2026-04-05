# TiDB/TiKV Operator Architecture Research

## CRD Types
- **TidbCluster**: Root CRD defining desired state of entire cluster (PD, TiKV, TiDB components)
- **TidbMonitor**: Monitoring configuration
- **TidbInitializer**: Initialization jobs
- **Backup**: One-shot backup operations
- **Restore**: Restoration procedures
- **BackupSchedule**: Recurring backup scheduling

## Core Components
- **tidb-controller-manager**: Reconciliation engine. Watches CRDs, reconciles StatefulSets/Services/ConfigMaps.
- **tidb-scheduler**: Optional TiDB-specific pod scheduling.
- **tidb-admission-webhook**: Validates/mutates resources before creation.
- **discovery service**: Inter-component communication (PD, TiKV peer discovery).

## Reconciliation Pattern
1. User submits/modifies CRD object via kubectl
2. Controller-manager watches CRD changes
3. Reconciler compares desired state (CRD spec) with actual state (StatefulSets, Pods)
4. Creates/updates/deletes managed resources (StatefulSets, Services, ConfigMaps, PVCs)
5. Kubernetes handles Pod lifecycle from StatefulSet changes
6. Status updated on CRD to reflect actual state

## V2 Architecture (2025+)
- Built on controller-runtime framework
- **Task-based reconciliation**: Composable tasks instead of monolithic reconcile functions
- **Three-tier CRD hierarchy**: Cluster → Component Groups (PDGroup, TiKVGroup) → Instances
- Each component group has independent scaling and configuration

## Key Patterns for Our Operator
1. **StatefulSet per component**: PD gets StatefulSet, TiKV gets StatefulSet, SurrealDB gets Deployment
2. **Headless Service for discovery**: PD peers need stable DNS names
3. **ConfigMap for configuration**: Each component gets its own ConfigMap
4. **Status conditions**: Track phase (Pending, Running, Upgrading, Failed) + per-component readiness
5. **Owner references**: All managed resources owned by the cluster CR for cascading delete

## Sources
- https://docs.pingcap.com/tidb-in-kubernetes/stable/architecture/
- https://dataturbo.medium.com/tidb-operator-v2-a-deep-dive-into-design-and-advantages-116cf6789c61
