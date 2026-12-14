using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ARI.LLM;

internal static class ToolHistory
{
    private const int RESULT_FIRST_LINE_CHARS = 160;
    private const int ARG_VALUE_CHARS = 1500;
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
                batches.Add(current.Select(c =>
                {
                    if (keepResults)
                        return new HistoryToolCall(c.Name, Whole(c.Args), c.Result ?? "");
                    (string args, string leftOut) = TrimArgs(c.Args);
                    return new HistoryToolCall(c.Name, args, Stub(c.Result ?? "") + leftOut);
                }).ToList());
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

    // A long value is left out whole and named beside the result instead. ARI writes new calls in the style of the ones she sees here, so a value
    // cut short with a note in it came back as the real argument: picture prompts were sent ending in "… (708 chars)".
    internal static (string Args, string LeftOut) TrimArgs(string argsJson)
    {
        try
        {
            // Tolerates repeated keys, unlike JsonNode.
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (argsJson, "");
            JsonObject kept = new();
            List<string> leftOut = new();
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.GetRawText().Length > ARG_VALUE_CHARS)
                    leftOut.Add(p.Name);
                else
                    kept[p.Name] = JsonNode.Parse(p.Value.GetRawText());
            }
            return (kept.ToJsonString(relaxed), leftOut.Count == 0 ? "" : $" [too long to keep here: {string.Join(", ", leftOut)}]");
        }
        // A call stopped while it was being written is kept half-finished, and the model server refuses a conversation with one in it.
        catch (JsonException) { return ("{}", ""); }
    }
}
