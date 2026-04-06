using System.Text.Json.Serialization;

namespace SurrealDb.Operator.Crd;

[JsonConverter(typeof(JsonStringEnumConverter<BackupMethod>))]
public enum BackupMethod
{
  [JsonStringEnumMemberName("Restic")]
  Restic,
  [JsonStringEnumMemberName("Rclone")]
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
  [JsonStringEnumMemberName("Soft")]
  Soft,
  [JsonStringEnumMemberName("Hard")]
  Hard,
}
