using System.Text.Json.Serialization;

namespace ARI.LLM;

[JsonConverter(typeof(JsonStringEnumConverter<MessageRole>))]
public enum MessageRole
{
    [JsonStringEnumMemberName("system")] System,
    [JsonStringEnumMemberName("user")] User,
    [JsonStringEnumMemberName("assistant")] Assistant,
    [JsonStringEnumMemberName("tool")] Tool,
}

public static class MessageRoles
{
    public static string Wire(this MessageRole role) => role.ToString().ToLowerInvariant();

    // Messages read back from JSON carry the role as text.
    public static MessageRole? Parse(string? wire) => Enum.TryParse(wire, ignoreCase: true, out MessageRole role) ? role : null;
}
