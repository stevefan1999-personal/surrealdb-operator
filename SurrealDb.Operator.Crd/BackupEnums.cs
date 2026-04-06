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

[JsonConverter(typeof(JsonStringEnumConverter<BackupPhase>))]
public enum BackupPhase
{
  [JsonStringEnumMemberName("Waiting")]
  Waiting,
  [JsonStringEnumMemberName("InProgress")]
  InProgress,
  [JsonStringEnumMemberName("Active")]
  Active,
  [JsonStringEnumMemberName("Failed")]
  Failed,
  [JsonStringEnumMemberName("Expired")]
  Expired,
  [JsonStringEnumMemberName("NonExistent")]
  NonExistent,
}

[JsonConverter(typeof(JsonStringEnumConverter<RetentionPolicy>))]
public enum RetentionPolicy
{
  [JsonStringEnumMemberName("soft")]
  Soft,
  [JsonStringEnumMemberName("hard")]
  Hard,
}
