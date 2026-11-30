using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ARI.LLM;

[JsonConverter(typeof(JsonStringEnumConverter<TraceKind>))]
public enum TraceKind
{
    [JsonStringEnumMemberName("prompt")] Prompt,
    [JsonStringEnumMemberName("reasoning")] Reasoning,
    [JsonStringEnumMemberName("text")] Text,
    [JsonStringEnumMemberName("tool_call")] ToolCall,
    [JsonStringEnumMemberName("tool_result")] ToolResult,
}

public sealed class TraceStep
{
    public TraceKind Kind { get; set; }
    public string? Text { get; set; }
    public string? Name { get; set; }
    // JSON, on a tool call.
    public string? Args { get; set; }
}

public sealed class WebSource
{
    public string  Url     { get; set; } = "";
    public string? Content { get; set; }
}

public class Response : ThreadItem
{
    public State State { get; set; } = State.Streaming;

    [JsonIgnore]
    public List<ContentBlock> Content { get; set; } = new();

    // Null once the response is complete.
    [JsonIgnore]
    internal string? StreamText { get; set; }

    [JsonPropertyName("content")]
    public string ContentText => StreamText ?? string.Concat(Content.Select(b => b.ToString()));

    [JsonIgnore]
    internal Dictionary<string, Thread> Subthreads { get; } = new();

    // The single source of truth for what clients draw.
    [JsonPropertyName("blocks")]
    public IReadOnlyList<ContentBlock> Blocks
    {
        get
        {
            List<ContentBlock> blocks = Content.Count > 0 ? Content : ContentBlock.Parse(ContentText);
            foreach (Subthread sub in blocks.OfType<Subthread>())
                sub.Blocks = Subthreads.TryGetValue(sub.ChildKey, out Thread? child)
                    ? child.DisplayBlocks()
                    : sub.Blocks;
            return blocks;
        }
    }

    // Serialised so watching clients can show it streaming.
    [JsonPropertyName("isStreaming")]
    public bool IsStreamingJson => State == State.Streaming;

    // An earlier segment gets no footer.
    [JsonPropertyName("continued")]
    public bool Continued { get; set; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    // ThinkingSeconds counts only reasoning, not tool time.
    public double? ThinkingSeconds { get; set; }
    public double? PrefillSeconds { get; set; }
    public double? TypingSeconds { get; set; }
    public double? TotalSeconds { get; set; }
    public double? RecallSeconds { get; set; }
    public int? ToolCallCount { get; set; }
    public string? RecallNotes { get; set; }
    public string? ContextSummary { get; set; }
    public List<WebSource>? WebSources { get; set; }

    public int? AppraisalGrade { get; set; }
    public int? AppraisalSeconds { get; set; }

    public ResponseData Data { get; set; } = new();

    [JsonIgnore] internal bool UiOnly { get; set; }

    // A partial response must never re-enter the context.
    [JsonIgnore]
    public override string? Message => State == State.Complete ? ContentText : null;
    public override string  AuthorName { get; init; } = "ARI";

    // Prose only: the cards are display, not something the model said.
    [JsonIgnore]
    public override string? ContextText => (UiOnly || State != State.Complete)
        ? null
        : string.Concat(Content.OfType<TextBlock>().Select(b => b.Text))
              .Replace("<!--ari-batch-end-->", "")
              .Trim();

    [JsonIgnore]
    public string? Reasoning { get; set; }

    [JsonIgnore]
    public List<TraceStep>? Trace { get; set; }

    public override string ToString()
    {
        StringBuilder sb = new StringBuilder();
        sb.Append($"[{Timestamp:HH:mm}] A·R·I (thought for {ThinkingSeconds:F1}s):");
        if (RecallNotes != null)
        {
            IEnumerable<string> names = Regex.Matches(RecallNotes, @"^\[([^|\]]+)", RegexOptions.Multiline)
                            .Select(m => $"[{m.Groups[1].Value}]");
            sb.Append($"\n  Recalled Notes: {string.Join(", ", names)}");
        }
        sb.Append($"\n  {ContentText}");
        return sb.ToString();
    }
}
