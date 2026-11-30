namespace ARI.LLM;

public readonly struct ToolResult
{
    internal enum ContentKind { Text, Image, Wake }

    internal ContentKind Kind { get; }
    internal string      Text      { get; }   // set when Kind is Text
    internal byte[]      Bytes     { get; }   // set when Kind is Image
    internal string      MediaType { get; }   // e.g. "image/png"; empty for text
    internal string      Context   { get; }   // set when Kind is Wake — briefing for the new thread
    internal string      Title     { get; }   // set when Kind is Wake — title for the new thread
    internal string      Topic     { get; }   // set when Kind is Wake — the one thing this wake is about
    internal string      VisionNote { get; }  // set when Kind is Image — extra text alongside the image_url part
    internal DateTime?   SendAt    { get; }   // set when Kind is Wake and the message should wait until then

    private ToolResult(ContentKind kind, string text, byte[] bytes, string mediaType, string context = "", string title = "", string topic = "", string visionNote = "", DateTime? sendAt = null)
    {
        SendAt    = sendAt;
        Kind      = kind;
        Text      = text;
        Bytes     = bytes;
        MediaType = mediaType;
        Context   = context;
        Title     = title;
        Topic     = topic;
        VisionNote = visionNote;
    }

    internal static ToolResult AsText(string text)
        => new(ContentKind.Text, text, Array.Empty<byte>(), "");

    internal static ToolResult AsImage(byte[] bytes, string mediaType, string visionNote = "")
        => new(ContentKind.Image, "", bytes, mediaType, visionNote: visionNote);

    internal static ToolResult AsWake(string content, string context, string title = "", string topic = "", DateTime? sendAt = null)
        => new(ContentKind.Wake, content, Array.Empty<byte>(), "", context, title, topic, sendAt: sendAt);

    public static implicit operator ToolResult(string text) => AsText(text);
}

internal static class ToolResultTasks
{
    internal static async Task<ToolResult> AsToolResult(this Task<string> task) => await task;

    // Anything that isn't a success is an error, so a failed edit is never taken as done.
    internal static async Task<ToolResult> AsMutationResult(this Task<string> task)
    {
        string r = await task;
        bool ok = r.StartsWith("Successfully", StringComparison.Ordinal) || ToolCallParser.IsError(r);
        return ok ? r : "Error: " + r;
    }
}

internal readonly record struct ToolSize(int Chars, int Lines, int Tokens)
{
    internal string Describe()
    {
        string bytes = Chars >= 1_000_000 ? $"{Chars / 1_000_000.0:0.#} MB" : $"{Math.Max(1, Chars / 1000):N0} KB";
        return $"{Lines:N0} lines ({bytes}, about {Tokens:N0} tokens)";
    }
}
