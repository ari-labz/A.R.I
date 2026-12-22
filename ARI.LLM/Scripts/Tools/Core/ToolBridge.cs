using System.Text.Json;

namespace ARI.LLM;

// Lets a Python program from run_code call her reading tools as functions: ari.search_files(pattern="x").
// Ten lookups become one model step, and only what the program prints comes back, not every result.
// Only tools that just read are reachable, each goes through its normal checks, and results from outside
// carry the same warning as when she calls them herself.
internal sealed class ToolBridge(Thread thread)
{
    private const int MAX_CALLS        = 200;
    private const int MAX_RESULT_CHARS = 40_000;

    // Running code, switching what the chat is doing, or loading tools belong to her own turn, not to a program.
    private static readonly HashSet<string> never = new(StringComparer.OrdinalIgnoreCase) { "run_code", "shell", "think", "switch_pipeline", "request_tools", "tool_search" };

    private int calls;

    internal int Calls => calls;

    // Written next to the program, so `import ari` finds it.
    internal const string MODULE = """
import json as _json, sys as _sys

def __getattr__(name):
    if name.startswith("__"):
        raise AttributeError(name)
    def call(**args):
        _sys.stdout.write("\x1eARI_CALL " + _json.dumps({"tool": name, "args": args}) + "\n")
        _sys.stdout.flush()
        reply = _json.loads(_sys.stdin.readline() or '{"error": "ARI stopped answering"}')
        if "error" in reply:
            raise RuntimeError(reply["error"])
        return reply["result"]
    return call
""";

    internal static bool Wants(string code)
        => code.Contains("import ari", StringComparison.Ordinal) || code.Contains("ari.", StringComparison.Ordinal);

    internal static string Usable(Thread thread)
        => string.Join(", ", thread.toolAccess.Where(kv => kv.Value == ToolAccess.Read && !never.Contains(kv.Key) && thread.tools.ContainsKey(kv.Key))
                                              .Select(kv => kv.Key).OrderBy(n => n));

    internal async Task<string> Answer(string requestJson)
    {
        string name;
        string args;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestJson);
            name = doc.RootElement.GetProperty("tool").GetString() ?? "";
            args = doc.RootElement.TryGetProperty("args", out JsonElement a) ? a.GetRawText() : "{}";
        }
        catch { return Error("the request wasn't valid"); }

        if (Interlocked.Increment(ref calls) > MAX_CALLS)
            return Error($"more than {MAX_CALLS} tool calls in one program; do this in smaller steps");
        if (never.Contains(name) || !thread.tools.TryGetValue(name, out var tool))
            return Error($"there is no tool called {name} here. Tools a program can call: {Usable(thread)}");
        if (!thread.toolAccess.TryGetValue(name, out ToolAccess access) || access != ToolAccess.Read)
            return Error($"{name} changes things, so a program can't call it. Call it yourself as a normal tool call");
        if (tool.PreCheck?.Invoke(args) is { } refused)
            return Error(refused);

        ToolResult result = await tool.Execute(args);
        if (tool.PostRun is not null)
            result = tool.PostRun(args, result);
        string text = result.Kind switch
        {
            ToolResult.ContentKind.Text  => result.Text,
            ToolResult.ContentKind.Image => "(a picture, which a program can't look at; call this tool yourself to see it)" + (result.VisionNote.Length > 0 ? " " + result.VisionNote : ""),
            _ => "(no text result)",
        };
        if (text.Length > MAX_RESULT_CHARS)
            text = text[..MAX_RESULT_CHARS] + "\n… (cut)";
        return JsonSerializer.Serialize(new { result = OutsideText.Mark(name, text) });
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message });
}
