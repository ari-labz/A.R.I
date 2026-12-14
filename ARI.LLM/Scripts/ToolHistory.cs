using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ARI.LLM;

internal static class ToolHistory
{
    private const int RESULT_FIRST_LINE_CHARS = 160;
    private const int ARG_VALUE_CHARS = 160;
    private static readonly JsonSerializerOptions relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Calls issued together stay together.
    internal static List<IReadOnlyList<HistoryToolCall>> Batches(IEnumerable<TraceStep> trace, bool keepResults = false)
    {
        List<IReadOnlyList<HistoryToolCall>> batches = new();
        List<(string Name, string Args, string? Result)> current = new();
        bool resultsSeen = false;

        void Flush()
        {
            if (current.Count > 0)
                batches.Add(current.Select(c => keepResults
                    ? new HistoryToolCall(c.Name, Whole(c.Args), c.Result ?? "")
                    : new HistoryToolCall(c.Name, Whole(ShrinkArgs(c.Args)), Stub(c.Result ?? ""))).ToList());
            current.Clear();
        }

        foreach (TraceStep step in trace)
        {
            if (step.Kind == TraceKind.ToolCall && step.Name is { } name)
            {
                if (resultsSeen)
                {
                    Flush();
                    resultsSeen = false;
                }
                current.Add((name, step.Args ?? "{}", null));
            }
            else if (step.Kind == TraceKind.ToolResult)
            {
                int i = current.FindIndex(c => c.Result is null && c.Name == step.Name);
                if (i >= 0)
                    current[i] = current[i] with { Result = step.Text ?? "" };
                resultsSeen = true;
            }
        }
        Flush();
        return batches;
    }

    // So it's clear what was cut.
    internal static string Stub(string result)
    {
        string trimmed = result.Trim();
        string[] lines = trimmed.Split('\n');
        string first   = lines[0].Trim();
        if (lines.Length == 1 && first.Length <= RESULT_FIRST_LINE_CHARS)
            return first;
        if (first.Length > RESULT_FIRST_LINE_CHARS)
            first = first[..RESULT_FIRST_LINE_CHARS] + "…";
        return $"{first} … [earlier output, {lines.Length} lines — not kept; re-run the tool if you need it]";
    }

    // A call stopped while it was being written is kept half-finished, and the model server refuses a conversation with one in it, so every later
    // message in that chat failed.
    private static string Whole(string args)
    {
        try
        {
            using JsonDocument _ = JsonDocument.Parse(args);
            return args;
        }
        catch (JsonException) { return "{}"; }
    }

    internal static string ShrinkArgs(string argsJson)
    {
        try
        {
            // Tolerates repeated keys, unlike JsonNode.
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return argsJson;
            JsonObject obj = new();
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                obj[p.Name] = p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > ARG_VALUE_CHARS } s
                    ? $"{s[..ARG_VALUE_CHARS]}… ({s.Length} chars)"
                    : JsonNode.Parse(p.Value.GetRawText());
            return obj.ToJsonString(relaxed);
        }
        catch (Exception) { return argsJson.Length > ARG_VALUE_CHARS ? argsJson[..ARG_VALUE_CHARS] + "…" : argsJson; }
    }
}
