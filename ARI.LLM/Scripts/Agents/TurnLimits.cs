namespace ARI.LLM;

/// <summary>Hard per-turn limits on tool calls, enforced in code because a small model ignores "stop" in a tool result.
/// Two rules: a few tools have a ceiling per turn, and the same call (same tool, same arguments) can't be made a third time.</summary>
internal static class TurnLimits
{
    // Ceilings sit where only a runaway loop reaches them. A user asking for 10 pictures stays well under 20.
    private static readonly Dictionary<string, int> perTurn = new(StringComparer.OrdinalIgnoreCase)
    {
        ["propose_persona_edit"] = 1,
        ["generate_image"]       = 20,
    };

    // A second identical call is allowed (a retry after a fix); the third is refused.
    private const int IDENTICAL_LIMIT = 2;

    // Tools where repeating the exact same call is normal: waiting on a job, re-running a build or test after an edit.
    private static readonly HashSet<string> repeatsAllowed = new(StringComparer.OrdinalIgnoreCase)
        { "jobs", "shell", "run_code", "build_project", "read_file", "preview_file", "git_status", "git_diff" };

    /// <summary>Counts the call and returns a refusal when it is over a limit, or null when it may run.</summary>
    internal static string? Check(Dictionary<string, int> counts, string tool, string argsJson)
    {
        int made = counts.TryGetValue(tool, out int n) ? n : 0;
        if (perTurn.TryGetValue(tool, out int cap) && made >= cap)
            return $"[System: {tool} can be used {cap} time{(cap == 1 ? "" : "s")} per reply and that is used up. Don't call it again in this reply; carry on with the rest, or reply to the user.]";
        counts[tool] = made + 1;

        if (repeatsAllowed.Contains(tool))
            return null;
        string key = tool + "\u0000" + argsJson.Trim();
        int same = counts.TryGetValue(key, out int s) ? s : 0;
        if (same >= IDENTICAL_LIMIT)
            return $"[System: you have already made this exact {tool} call {same} times in this reply. It won't give a different answer; use what you have, change the arguments, or reply to the user.]";
        counts[key] = same + 1;
        return null;
    }
}
