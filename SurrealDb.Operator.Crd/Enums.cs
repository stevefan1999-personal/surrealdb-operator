using System.Text.Json.Serialization;

namespace SurrealDb.Operator.Crd;

[JsonConverter(typeof(JsonStringEnumConverter<StorageBackend>))]
public enum StorageBackend
{
  [JsonStringEnumMemberName("Memory")]
  Memory,
  [JsonStringEnumMemberName("TiKV")]
  TiKV,
  [JsonStringEnumMemberName("RocksDb")]
  RocksDb
}
