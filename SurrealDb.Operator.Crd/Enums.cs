namespace SurrealDb.Operator.Crd;

public enum ClusterPhase
{
  Pending,
  Provisioning,
  Running,
  Scaling,
  Upgrading,
  Failed,
  Deleting
}

public enum StorageBackend
{
  Memory,
  TiKV,
  RocksDb
}
