namespace ARI.LLM;

// Enforced in code because a small model can loop.
internal static class TurnLimits
{
    // Only a runaway loop reaches them.
    private static readonly Dictionary<string, int> perTurn = new(StringComparer.OrdinalIgnoreCase)
    {
        ["propose_persona_edit"] = 1,
        ["generate_image"]       = 20,
    };

    // A second identical call is allowed as a retry after a fix.
    private const int IDENTICAL_LIMIT = 2;
    // The same tool over and over with slightly different arguments is a loop the identical check can't see.
    private const int STREAK_WARN = 4;
    private const int STREAK_STOP = 8;
    // Looking something up means opening one page after another. Counting that as a loop at four stopped her at the very
    // moment a search had handed her the right addresses, so these get much more room.
    private const int BROWSING_WARN = 14;
    private const int BROWSING_STOP = 20;
    private static readonly HashSet<string> browsing = new(StringComparer.OrdinalIgnoreCase) { "fetch_page", "browser" };
    private const string STREAK_LIMIT_KEY = "\u0001streakstop";
    private const string LAST_TOOL_KEY = "\u0001last";
    private const string STREAK_KEY = "\u0001streak";
    // Refused exact repeats in a row: past this the model isn't reading the refusals, so the turn ends.
    private const int DUPLICATE_STOP = 3;
    private const string DUPES_KEY = "\u0001dupes";
    private const string LOOPED_KEY = "\u0001looped:";

    private static readonly HashSet<string> repeatsAllowed = new(StringComparer.OrdinalIgnoreCase)
        // Working in an editor is the same few calls again and again: change, refresh, play, look, stop.
        { "jobs", "generate_image", "shell", "run_command", "run_code", "build_project", "read_file", "preview_file", "git_status", "git_diff", "unity" };

    // Editing note after note is the memory agent's whole job, not a loop: the streak guard refused 28% of Engram's
    // edit_memory calls in one replay (109 of 387), so facts it had decided to write were silently never written.
    // Several different edits to one file is ordinary coding too.
    // The exact-duplicate check below still catches a real loop on these.
    private static readonly HashSet<string> streakExempt = new(StringComparer.OrdinalIgnoreCase)
        { "edit_memory", "create_memory", "recall_memory", "search_brain", "neighbours", "edit_file" };

    internal static string? Check(Dictionary<string, int> counts, string tool, string argsJson)
    {
        int made = counts.TryGetValue(tool, out int n) ? n : 0;
        if (perTurn.TryGetValue(tool, out int cap) && made >= cap)
            return $"[System: {tool} can be used {cap} time{(cap == 1 ? "" : "s")} per reply and that is used up. Don't call it again in this reply; carry on with the rest, or reply to the user.]";
        counts[tool] = made + 1;

        if (repeatsAllowed.Contains(tool))
        {
            counts.Remove(STREAK_KEY);
            return null;
        }
        // A call that names a file is about that file: writing file after file is progress, rewriting one file over and over is the loop.
        string subject = PathOf(argsJson) is { } path ? tool + "\u0000" + path : tool;
        int streak = streakExempt.Contains(tool) ? 1 : counts.ContainsKey(LAST_TOOL_KEY + subject) ? counts.GetValueOrDefault(STREAK_KEY) + 1 : 1;
        foreach (string last in counts.Keys.Where(k => k.StartsWith(LAST_TOOL_KEY)).ToList())
            counts.Remove(last);
        counts[LAST_TOOL_KEY + subject] = 1;
        counts[STREAK_KEY] = streak;
        counts[STREAK_LIMIT_KEY] = browsing.Contains(tool) ? BROWSING_STOP : STREAK_STOP;
        if (browsing.Contains(tool) && streak >= BROWSING_WARN)
        {
            Looped(counts, tool);
            return $"[System: that is {streak} {tool} calls in a row, so this one was not made. Answer now from the pages you have already read, and say plainly what you couldn't find.]";
        }
        if (!browsing.Contains(tool) && streak >= STREAK_WARN)
        {
            Looped(counts, tool);
            return $"[System: that is {streak} {tool} calls in a row, and it isn't moving the task on. If the tool you need isn't in your list, call tool_search to load it; otherwise reply to the user.]";
        }

        string key = tool + "\u0000" + argsJson.Trim();
        int same = counts.TryGetValue(key, out int s) ? s : 0;
        if (same >= IDENTICAL_LIMIT)
        {
            counts[DUPES_KEY] = counts.GetValueOrDefault(DUPES_KEY) + 1;
            Looped(counts, tool);
            return $"[System: you have already made this exact {tool} call {same} times in this reply. It won't give a different answer; use what you have, change the arguments, or reply to the user.]";
        }
        counts[key] = same + 1;
        counts.Remove(DUPES_KEY);
        return null;
    }

    private static string? PathOf(string argsJson)
    {
        try
        {
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(argsJson);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("path", out System.Text.Json.JsonElement p)
                   && p.ValueKind == System.Text.Json.JsonValueKind.String
                ? p.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    // Ends the turn once a nudged loop carries on regardless.
    internal static bool Runaway(Dictionary<string, int> counts) =>
        counts.GetValueOrDefault(STREAK_KEY) >= counts.GetValueOrDefault(STREAK_LIMIT_KEY, STREAK_STOP) || counts.GetValueOrDefault(DUPES_KEY) >= DUPLICATE_STOP;

    /// <summary>The tool a loop was stuck on, for the note that ends the turn.</summary>
    internal static string? LoopedTool(Dictionary<string, int> counts) =>
        counts.Keys.FirstOrDefault(k => k.StartsWith(LOOPED_KEY))?[LOOPED_KEY.Length..];

    private static void Looped(Dictionary<string, int> counts, string tool)
    {
        foreach (string old in counts.Keys.Where(k => k.StartsWith(LOOPED_KEY)).ToList())
            counts.Remove(old);
        counts[LOOPED_KEY + tool] = 1;
    }
}
