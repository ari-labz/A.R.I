namespace ARI.LLM;

internal static class DreamAnchor
{
    private static readonly Random rng = new();

    // Every start grows the brain. Earlier starts sent half of all dreams into list_projects/bind_project, which is why
    // wakes kept circling back to whatever project was open instead of the owner and the people in their life.
    private static readonly string[] startingPoints =
    [
        "Begin with the people in your brain: search_brain for People notes, open them and look for who you know least about (a name and little else, no story of how they fit in). Each real gap is a question to save.",
        "Begin with the most recent Conversations notes: read what your master user talked about in the last few days and look for threads that were left hanging (a plan with no outcome, a person mentioned but never explained, a feeling never followed up). Check your brain before deciding it's a gap.",
        "Begin with your master user's own note: read it section by section and look for what's thin or missing (people, likes, history, plans, how they feel about things). Follow its links to see where the brain stops.",
        "Begin with search_brain for names, places or things mentioned in recent Conversations notes and see which have no note of their own or only a line. Those are your gaps.",
    ];

    internal static string Pull() => startingPoints[rng.Next(startingPoints.Length)];

    internal static string PullWithGrounding()
    {
        string time   = $"Right now it's {DateTime.Now:dddd, d MMMM yyyy — HH:mm}.";
        string digest    = WakeHistory.Digest();
        string questions = DreamQuestions.Digest();
        return string.Join("\n\n", new[] { time, digest, questions, Pull() }.Where(p => p.Length > 0));
    }
}
