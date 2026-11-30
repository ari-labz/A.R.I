using System.Text.Json.Serialization;

namespace ARI.LLM;

public class Attachment
{
    // Two messages can carry the same file name.
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required bool IsImage { get; init; }
    public string? MimeType { get; init; }

    // Excluded from history so it isn't sent twice.
    [JsonIgnore]
    public string Content { get; init; } = string.Empty;
}
