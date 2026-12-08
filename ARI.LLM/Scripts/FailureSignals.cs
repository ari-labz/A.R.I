using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using ARI.Common;

namespace ARI.LLM;

// Self-improvement, step 1: notice when a turn probably went wrong, without waiting for the owner to complain.
// Each signal names the DTI run it came from, so a later pass (or a person) can read the full request and reasoning
// and find the cause. Written to Logs/Signals (Signals.devrun in DevMode), one JSON line per signal.
internal static class FailureSignals
{
    private sealed class RunState
    {
        public HashSet<string> Registered { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? LastToolError;
        public bool SearchedTools;
    }

    private static readonly ConcurrentDictionary<string, RunState> runs = new();
    private static readonly object fileLock = new();

    private static readonly Regex toolNameInSchema = new(@"""name""\s*:\s*""([a-z][a-z0-9_]{2,})""", RegexOptions.Compiled);
    private static readonly Regex callPhrase = new(@"\b(?:call|calling|use|using|invoke|run|running)\s+(?:the\s+)?`?([a-z][a-z0-9_]{2,})`?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Agents whose replies the owner reads; a background agent's summary saying "can't" isn't a refusal to anyone.
    private static readonly HashSet<string> userFacing = new(StringComparer.OrdinalIgnoreCase) { "Dialogue", "TalkingAgent", "Speech", "Coder", "Subagent" };
    private static readonly Regex cantPhrase = new(@"\b(i can'?t|i cannot|i'm (not able|unable)|i don'?t have (a|any|the) (tool|way)|no way (for me )?to)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex correctionPhrase = new(
        @"\b(that'?s not (true|right|what)|you'?re wrong|you are wrong|don'?t invent|stop inventing|i (didn'?t|never) (say|said|tell|told|ask|asked)|not what i (said|asked|meant)|you (can|do) (do that|have (the|that) tool)|you have the tools?|please don'?t (ever )?do that|why did you)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string Dir => Paths.ServerDir(Shared.DevMode ? "Logs/Signals.devrun" : "Logs/Signals");

    internal static void OnRequest(SessionRecorder.Run run, object[]? toolSchemas)
    {
        if (toolSchemas is null)
            return;
        RunState s = runs.GetOrAdd(run.Id, _ => new RunState());
        string json = JsonSerializer.Serialize(toolSchemas);
        foreach (Match m in toolNameInSchema.Matches(json))
            s.Registered.Add(m.Groups[1].Value);
    }

    internal static void OnResponse(SessionRecorder.Run run, int step, string? reasoning, IEnumerable<string> calls)
    {
        if (!runs.TryGetValue(run.Id, out RunState? s) || string.IsNullOrEmpty(reasoning))
            return;
        List<string> emitted = calls.ToList();
        if (emitted.Count == 0)
            return;
        // The tool the reasoning finally says it will call ("I'll call present_image", "use `X`"), against what came out.
        // Only an explicit call phrase counts: a plan that lists later steps ("search first, then create_memory") is not a
        // mismatch. A planned tool that isn't registered means the grammar forced the call into another registered name
        // (present_image came out as propose_persona_edit).
        string tail = reasoning.Length > 600 ? reasoning[^600..] : reasoning;
        string? next = null;
        foreach (Match m in callPhrase.Matches(tail))
            if (ToolFactories.AllNames().Contains(m.Groups[1].Value, StringComparer.OrdinalIgnoreCase))
                next = m.Groups[1].Value;
        if (next is null || emitted.Contains(next, StringComparer.OrdinalIgnoreCase))
            return;
        List<string> planned = [next];
        List<string> missing = planned.Where(p => !s.Registered.Contains(p)).ToList();
        Write(run, missing.Count > 0 ? "planned_unregistered_tool" : "planned_other_tool", new()
        {
            ["step"] = step, ["planned"] = planned, ["emitted"] = emitted, ["not_registered"] = missing,
        });
    }

    internal static void OnToolCall(SessionRecorder.Run run, string name)
    {
        if (runs.TryGetValue(run.Id, out RunState? s) && name is "tool_search" or "request_tools" or "list_tools")
            s.SearchedTools = true;
    }

    internal static void OnToolResult(SessionRecorder.Run run, string name, string result)
    {
        if (!runs.TryGetValue(run.Id, out RunState? s))
            return;
        bool failed = result.StartsWith("Error", StringComparison.OrdinalIgnoreCase) || result.StartsWith("[Error", StringComparison.OrdinalIgnoreCase);
        s.LastToolError = failed ? $"{name}: {(result.Length > 200 ? result[..200] : result)}" : null;
    }

    internal static void OnEnd(SessionRecorder.Run run, string? reply)
    {
        if (!runs.TryRemove(run.Id, out RunState? s))
            return;
        if (s.LastToolError is { } error)
            Write(run, "tool_error_not_retried", new() { ["error"] = error });
        if (userFacing.Contains(run.Agent) && reply is { Length: > 0 } && cantPhrase.IsMatch(reply) && !s.SearchedTools)
            Write(run, "cant_without_tool_search", new() { ["reply"] = reply.Length > 200 ? reply[..200] : reply });
    }

    // The owner's own words are the strongest signal: a correction points back at the reply before it.
    internal static void OnUserLine(string threadKey, string speaker, string text)
    {
        if (speaker.Equals("ARI", StringComparison.OrdinalIgnoreCase) || !correctionPhrase.IsMatch(text))
            return;
        Append(new()
        {
            ["ts"] = DateTime.Now.ToString("O"), ["kind"] = "user_correction", ["thread"] = threadKey,
            ["text"] = text.Length > 300 ? text[..300] : text,
        });
    }

    private static void Write(SessionRecorder.Run run, string kind, Dictionary<string, object?> facts)
    {
        facts["ts"] = DateTime.Now.ToString("O");
        facts["kind"] = kind;
        facts["agent"] = run.Agent;
        facts["thread"] = run.ThreadKey;
        facts["run"] = run.Id;
        Append(facts);
    }

    private static void Append(Dictionary<string, object?> facts)
    {
        try
        {
            string file = Path.Combine(Dir, $"{DateTime.Now:yyyy-MM-dd}.jsonl");
            lock (fileLock)
                File.AppendAllText(file, JsonSerializer.Serialize(facts) + "\n");
        }
        catch { /* a signal is never worth failing a turn over */ }
    }
}
