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
    private const string LAST_TOOL_KEY = "\u0001last";
    private const string STREAK_KEY = "\u0001streak";

    private static readonly HashSet<string> repeatsAllowed = new(StringComparer.OrdinalIgnoreCase)
        { "jobs", "generate_image", "shell", "run_code", "build_project", "read_file", "preview_file", "git_status", "git_diff" };

    // Editing note after note is the memory agent's whole job, not a loop: the streak guard refused 28% of Engram's
    // edit_memory calls in one replay (109 of 387), so facts it had decided to write were silently never written.
    // The exact-duplicate check below still catches a real loop on these.
    private static readonly HashSet<string> streakExempt = new(StringComparer.OrdinalIgnoreCase)
        { "edit_memory", "create_memory", "recall_memory", "search_brain", "neighbours" };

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
        int streak = streakExempt.Contains(tool) ? 1 : counts.ContainsKey(LAST_TOOL_KEY + tool) ? counts.GetValueOrDefault(STREAK_KEY) + 1 : 1;
        foreach (string last in counts.Keys.Where(k => k.StartsWith(LAST_TOOL_KEY)).ToList())
            counts.Remove(last);
        counts[LAST_TOOL_KEY + tool] = 1;
        counts[STREAK_KEY] = streak;
        if (streak >= STREAK_WARN)
            return $"[System: that is {streak} {tool} calls in a row, and it isn't moving the task on. If the tool you need isn't in your list, call tool_search to load it; otherwise reply to the user.]";

        string key = tool + "\u0000" + argsJson.Trim();
        int same = counts.TryGetValue(key, out int s) ? s : 0;
        if (same >= IDENTICAL_LIMIT)
            return $"[System: you have already made this exact {tool} call {same} times in this reply. It won't give a different answer; use what you have, change the arguments, or reply to the user.]";
        counts[key] = same + 1;
        return null;
    }

    // Ends the turn once a nudged loop carries on regardless.
    internal static bool Runaway(Dictionary<string, int> counts) => counts.GetValueOrDefault(STREAK_KEY) >= STREAK_STOP;
}
