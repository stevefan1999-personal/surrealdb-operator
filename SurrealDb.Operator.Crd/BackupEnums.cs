using System.Text.Json.Serialization;

namespace SurrealDb.Operator.Crd;

[JsonConverter(typeof(JsonStringEnumConverter<RetentionPolicy>))]
public enum RetentionPolicy
{
  [JsonStringEnumMemberName("soft")]
  Soft,
  [JsonStringEnumMemberName("hard")]
  Hard,
}
