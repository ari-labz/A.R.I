using System.Text.RegularExpressions;

namespace ARI.LLM;

// Where a reminder comes back, and whether it is really her own sleep in a chat ending. Travels in the reminder's context, like ReachBy,
// since the calendar only stores text.
internal sealed record ReminderPlace(string? SetIn, bool NewChat, bool Slept)
{
    internal const string THIS_CHAT = "this_chat", NEW_CHAT = "new_chat";

    private static readonly Regex setIn = new(@"\n?\[from thread: (?<key>[^\]\s]+)\]", RegexOptions.Compiled);
    private const string NEW_CHAT_TAG = "\n[in a new chat]", SLEPT_TAG = "\n[slept]";

    internal string Tag(string? context) =>
        (context ?? "").TrimEnd() + (SetIn is null ? "" : $"\n[from thread: {SetIn}]") + (NewChat ? NEW_CHAT_TAG : "") + (Slept ? SLEPT_TAG : "");

    internal static (string Context, ReminderPlace Place) Untag(string context)
    {
        Match m = setIn.Match(context);
        ReminderPlace place = new(m.Success ? m.Groups["key"].Value : null, context.Contains(NEW_CHAT_TAG), context.Contains(SLEPT_TAG));
        return (setIn.Replace(context, "").Replace(NEW_CHAT_TAG, "").Replace(SLEPT_TAG, "").Trim(), place);
    }
}
