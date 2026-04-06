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
  [JsonStringEnumMemberName("waiting")]
  Waiting,
  [JsonStringEnumMemberName("inProgress")]
  InProgress,
  [JsonStringEnumMemberName("active")]
  Active,
  [JsonStringEnumMemberName("failed")]
  Failed,
  [JsonStringEnumMemberName("expired")]
  Expired,
  [JsonStringEnumMemberName("nonExistent")]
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
