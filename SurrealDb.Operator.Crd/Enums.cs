using System.Text.Json.Serialization;

namespace SurrealDb.Operator.Crd;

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
