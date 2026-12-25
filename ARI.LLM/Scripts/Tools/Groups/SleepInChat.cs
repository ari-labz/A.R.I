using System.Text.Json;
using ARI.Common;

namespace ARI.LLM;

// The dream's sleep, for a conversation: she stops, and at the time she picked she carries on in the same chat without being asked.
// Kept as a calendar reminder, so it survives a restart, shows in list_events and can be cancelled with delete_entry.
internal sealed class SleepInChat(Thread thread) : Tool
{
    private const int MAX_DAYS = 7;
    // Checking on something every few minutes is fine; doing it all night with nobody there isn't.
    private const int MAX_IN_A_ROW = 20;

    internal override string Name => "sleep";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "sleep",
            description = "Stop here and carry on by yourself later, in this same chat. For your own work: waiting for something to finish or change, or checking again in a while. " +
                          "To remind THEM of something use create_reminder. You wake even if they write in the meantime; delete_entry cancels it. After calling it, say in a few words when you'll be back.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    until = new { type = "string", description = "How long, like \"20 minutes\" or \"2 hours\", or a local time like \"07:30\". At least a minute, at most a week." },
                    note  = new { type = "string", description = "What to do when you wake, for yourself." },
                },
                required = new[] { "until", "note" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (Modules.Calendar is not { } calendar)
            return Task.FromResult<ToolResult>("Error: you can't sleep right now, because the calendar that wakes you isn't running.");
        JsonElement root = ToolArgs.Parse(argsJson);
        string note = ToolArgs.Str(root, "note"), until = ToolArgs.Str(root, "until");
        if (note.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'note' is required, or you won't know why you woke.");
        if (!ToolArgs.TryDelay(root, "until", out DateTime wakeAt) && (Wake.ParseSendAt(until, DateTime.Now) is not { } clock || (wakeAt = clock) == default))
            return Task.FromResult<ToolResult>($"Error: \"{until}\" isn't a time you can use. Give a length like \"20 minutes\", or a local time like \"07:30\".");
        if (wakeAt > DateTime.Now.AddDays(MAX_DAYS))
            return Task.FromResult<ToolResult>($"Error: that's longer than {MAX_DAYS} days. Use create_reminder for something that far off.");
        if (WokenInARow() >= MAX_IN_A_ROW)
            return Task.FromResult<ToolResult>($"Error: you've woken yourself {MAX_IN_A_ROW} times here without hearing from them. Tell them where things stand and stop.");

        long id = calendar.CreateReminder($"Asleep: {thread.Title ?? "this chat"}", wakeAt, note, new ReminderPlace(thread.Key, NewChat: false, Slept: true).Tag(null), null, null);
        thread.AsleepAgain = true;
        return Task.FromResult<ToolResult>($"Asleep until {wakeAt:g} [{id}]. Say in a few words when you'll be back, and call nothing else.");
    }

    private int WokenInARow() =>
        thread.History.OfType<Prompt>().Reverse().TakeWhile(p => p.AuthorName == LLMModule.REPORT_AUTHOR).Count(p => p.Text?.StartsWith(LLMModule.WOKE_UP, StringComparison.Ordinal) == true);
}
