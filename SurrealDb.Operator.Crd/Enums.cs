using System.Text.Json.Serialization;

namespace SurrealDb.Operator.Crd;

[JsonConverter(typeof(JsonStringEnumConverter<ClusterPhase>))]
public enum ClusterPhase
{
  [JsonStringEnumMemberName("pending")]
  Pending,
  [JsonStringEnumMemberName("provisioning")]
  Provisioning,
  [JsonStringEnumMemberName("running")]
  Running,
  [JsonStringEnumMemberName("scaling")]
  Scaling,
  [JsonStringEnumMemberName("upgrading")]
  Upgrading,
  [JsonStringEnumMemberName("failed")]
  Failed,
  [JsonStringEnumMemberName("deleting")]
  Deleting
}

[JsonConverter(typeof(JsonStringEnumConverter<StorageBackend>))]
public enum StorageBackend
{
  [JsonStringEnumMemberName("memory")]
  Memory,
  [JsonStringEnumMemberName("tikv")]
  TiKV,
  [JsonStringEnumMemberName("rocksdb")]
  RocksDb
}
