using System.Text.Json.Serialization;

namespace SurrealDb.Operator.Crd;

[JsonConverter(typeof(JsonStringEnumConverter<BackupMethod>))]
public enum BackupMethod
{
  [JsonStringEnumMemberName("restic")]
  Restic,
  [JsonStringEnumMemberName("rclone")]
  Rclone,
}

[JsonConverter(typeof(JsonStringEnumConverter<RetentionPolicy>))]
public enum RetentionPolicy
{
  [JsonStringEnumMemberName("soft")]
  Soft,
  [JsonStringEnumMemberName("hard")]
  Hard,
}
