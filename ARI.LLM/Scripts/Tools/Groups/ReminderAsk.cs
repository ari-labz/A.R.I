using System.Text.RegularExpressions;

namespace ARI.LLM;

// What someone's own words say about being reminded, checked in code: about one time in three "call me in 3 hours" got a cheerful
// "set!" with nothing set, or a written reminder instead of a call.
internal static class ReminderAsk
{
    private const string WHEN = @"(back )?(in|at|on|tomorrow|tonight|later|this|next|every|after|when)\b";
    private const string OPENING = @"(^|[.!?,;]\s*|\b(and|then|please|can you|could you|will you|would you)\s+)";

    private static readonly Regex toBeCalled = new($@"{OPENING}(call|ring|phone) me {WHEN}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex toBeReminded = new($@"{OPENING}remind me\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool WantsCall(Thread? thread) => LastSaid(thread) is { } said && toBeCalled.IsMatch(said);

    /// <summary>What to tell her when she is finishing a turn that was asked for a reminder and set none. Null when nothing is owed.</summary>
    internal static string? Owed(Thread thread, string reply, IReadOnlyDictionary<string, int> callsMade)
    {
        // A question back ("what time?") is a fair answer.
        if (!thread.tools.ContainsKey("create_reminder") || callsMade.ContainsKey("create_reminder") || callsMade.ContainsKey("create_event") || reply.Contains('?'))
            return null;
        if (LastSaid(thread) is not { } said || !toBeCalled.IsMatch(said) && !toBeReminded.IsMatch(said))
            return null;
        return "[System: they asked to be reminded and nothing has been set: no create_reminder call was made. Make it now, then tell them it's done.]";
    }

    private static string? LastSaid(Thread? thread) =>
        thread is { Internal: false } && thread.History.OfType<Prompt>().LastOrDefault()?.Text is { } text ? VoiceNotes.Strip(text) : null;
}
