using System.Text.Json.Serialization;

namespace ARI.LLM;

public class Prompt : ThreadItem
{
    // Matches the original UserMessage shape.
    [JsonPropertyName("content")]
    public required string Text { get; init; }

    [JsonPropertyName("username")]
    public string Username => AuthorName;

    // So the client can tell its own message when it comes back.
    [JsonPropertyName("clientId")]
    public string? ClientId { get; init; }

    public List<Attachment>? Attachments { get; init; }

    // The words inside documents uploaded to the workspace and pages linked in the message, read after it arrives.
    // Only Engram and the chat log use them: the model opens the files and pages itself.
    [JsonIgnore]
    public IReadOnlyList<SourceText> Sources { get { lock (sources) return sources.ToList(); } }
    private readonly List<SourceText> sources = new();
    public void AddSource(SourceText source) { lock (sources) sources.Add(source); }

    [JsonIgnore]
    public override string? Message => Text;

    // Replayed exactly, so the cache stays warm.
    [JsonIgnore]
    public string? SentText { get; set; }

    // Sent as a message of its own, never joined to the one before it.
    [JsonIgnore]
    internal bool OnItsOwn { get; init; }

    // Chat history skips empty items, so it gets placeholder text.
    [JsonIgnore]
    public override string? ContextText => string.IsNullOrWhiteSpace(Text) && Attachments is { Count: > 0 }
        ? $"[sent with no message text — attachments: {string.Join(", ", Attachments.Select(a => a.Name))}]"
        : Text;

    public override string ToString() =>
        $"[{Timestamp:HH:mm}] {AuthorName}: {Text}";
}

public sealed record SourceText(string Name, string Kind, string Text);

public class InternalPrompt : ThreadItem
{
    public required string Text { get; init; }

    [JsonIgnore]
    public override string? Message => Text;

    public override string ToString() =>
        $"[{Timestamp:HH:mm}] [internal] {Text}";
}
