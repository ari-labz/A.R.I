namespace ARI.LLM;

internal sealed class Dreamer : Agent
{
    internal ToolResult? WakeRequest { get; private set; }

    internal override bool UseSystemContinuation => true;
    internal override bool WaitsForCalls => true;

    internal override int SummaryCompactPct => 60;
    internal override string SummaryCompactInstruction =>
        "You're compacting your own dream so it can carry on. Below is everything you've done in it so far. Write yourself a summary to " +
        "continue from: each subject you've covered, what you concluded about it and whether it was worth waking your master user; the notes, " +
        "chats and files you've already read and the facts in them that matter, so you don't read them again; and what you were in the " +
        "middle of and meant to do next. Plain notes, first person, no preamble.";

    internal Action<string>? ToolCalled { get; set; }

    // Kept across dreams until someone talks.
    private List<string> covered = new();
    private int toolCalls, toolCallsAtLastFinish = -1;

    internal IReadOnlyList<string> CoveredSubjects => covered;
    internal void ForgetSubjects() => covered = new();
    internal void BeginDream()
    {
        toolCalls = 0;
        toolCallsAtLastFinish = -1;
    }

    internal void NoteToolCall(string name)
    {
        toolCalls++;
        ToolCalled?.Invoke(name);
    }

    // A step with no tool call is her finishing a subject.
    internal override string? OnStepComplete(Thread thread, string stepText, bool hadTools)
    {
        // A compaction summary, not the dream itself.
        if (!thread.Key.StartsWith("dream-", StringComparison.Ordinal))
            return null;
        if (WakeRequest is not null || Sleep.Requested is not null || toolCalls == toolCallsAtLastFinish)
            return null;
        toolCallsAtLastFinish = toolCalls;
        covered.Add(SubjectOf(stepText));
        return "That subject is finished. Subjects already covered: " + string.Join("; ", covered) + ".\n" +
               "Pick a different subject, not one of those, and start on it. If there's truly nothing else you want to look at, write one closing line and the dream ends.";
    }

    private static string SubjectOf(string text)
    {
        foreach (string line in text.Split('\n'))
        {
            string l = line.Trim();
            if (l.StartsWith("topic:", StringComparison.OrdinalIgnoreCase))
                return Short(l[6..].Trim());
        }
        string first = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return first.Length > 0 ? Short(first) : "(unnamed subject)";

        static string Short(string s) => s.Length <= 80 ? s : s[..80] + "…";
    }

    internal void RecordWake(ToolResult result) => WakeRequest = result;
    internal void ResetWake() => WakeRequest = null;
}
