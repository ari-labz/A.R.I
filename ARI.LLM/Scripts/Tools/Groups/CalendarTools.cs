using System.Text.Json;
using System.Text.RegularExpressions;
using ARI.Common;

namespace ARI.LLM;


internal static class CalendarRecurrence
{
    internal static Recurrence? FromArgs(JsonElement root)
    {
        string frequencyText = root.TryGetProperty("repeat", out JsonElement f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? "none" : "none";
        if (!Enum.TryParse(frequencyText, true, out RecurrenceFrequency frequency) || frequency == RecurrenceFrequency.None)
            return null;

        int interval = root.TryGetProperty("repeat_interval", out JsonElement iv) && iv.ValueKind == JsonValueKind.Number ? Math.Max(1, iv.GetInt32()) : 1;

        List<DayOfWeek> days = new();
        if (root.TryGetProperty("repeat_days", out JsonElement d) && d.ValueKind == JsonValueKind.Array)
            foreach (JsonElement entry in d.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.String && Enum.TryParse(entry.GetString(), true, out DayOfWeek day))
                    days.Add(day);

        DateTime? until = root.TryGetProperty("repeat_until", out JsonElement u) && u.ValueKind == JsonValueKind.String
            && DateTime.TryParse(u.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime untilValue) ? untilValue : null;

        int? count = root.TryGetProperty("repeat_count", out JsonElement c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : null;

        return new Recurrence(frequency, interval, days, until, count);
    }
}

internal sealed class CreateEvent : Tool
{
    internal override string Name => "create_event";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "create_event",
            description = "Add an event to ARI's calendar (working hours, a birthday, a trip, a deadline). Use it whenever the owner mentions a date that matters to them: a birthday or anniversary repeats yearly as a whole-day event. Set remind_before_minutes when they'll want a heads-up; for something that needs preparing (a card, a present, booking) a week ahead (10080) is usual. Whole-day events without a reminder still get a look-ahead from you once in the week before. Use create_reminder when you need to do or say something specific at a given time. Call get_time first whenever the date is relative (\"today\", \"tomorrow\", \"next Friday\") — never guess the current date.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    title        = new { type = "string", description = "Short name for the event, e.g. \"Work\" or \"Brother's birthday\"." },
                    start        = new { type = "string", description = "ISO date/time the event starts." },
                    end          = new { type = "string", description = "ISO date/time the event ends. Can be a later day than start for a multi-day event." },
                    is_whole_day = new { type = "boolean", description = "True if this is an all-day event — start/end are still required (use midnight for both) but time-of-day is ignored." },
                    notes        = new { type = "string", description = "Optional free-text detail." },
                    remind_before_minutes = new { type = "integer", description = "Optional. Have ARI message the owner this many minutes before the event starts (60 = an hour, 1440 = a day). Leave out for no reminder." },
                    repeat          = new { type = "string", @enum = new[] { "none", "daily", "weekly", "monthly", "yearly" }, description = "How this repeats. 'none' (default) never repeats." },
                    repeat_interval = new { type = "integer", description = "Repeat every N units of `repeat` (e.g. 2 with 'weekly' = every 2 weeks). Defaults to 1." },
                    repeat_days     = new { type = "array", items = new { type = "string", @enum = new[] { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" } }, description = "Only for 'weekly': which days it lands on, e.g. every weekday = [Monday..Friday]." },
                    repeat_until    = new { type = "string", description = "Optional ISO date/time — the recurrence stops after this point." },
                    repeat_count    = new { type = "integer", description = "Optional — the recurrence stops after this many occurrences." },
                },
                required = new[] { "title", "start", "end" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (Modules.Calendar is not { } calendar)
            return Task.FromResult<ToolResult>("The calendar isn't available right now.");
        JsonElement root = ToolArgs.Parse(argsJson);

        string title = ToolArgs.Str(root, "title");
        if (title.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'title' is required.");
        if (!ToolArgs.TryDateTime(root, "start", out DateTime start))
            return Task.FromResult<ToolResult>("Error: 'start' must be a valid ISO date/time.");
        if (!ToolArgs.TryDateTime(root, "end", out DateTime end))
            return Task.FromResult<ToolResult>("Error: 'end' must be a valid ISO date/time.");
        bool isWholeDay = root.TryGetProperty("is_whole_day", out JsonElement w) && w.ValueKind == JsonValueKind.True;
        string? notes = root.TryGetProperty("notes", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;

        int? remind = root.TryGetProperty("remind_before_minutes", out JsonElement rm) && rm.ValueKind == JsonValueKind.Number && rm.TryGetInt32(out int rmv) && rmv > 0 ? rmv : null;
        long id = calendar.CreateEvent(title, start, end, isWholeDay, notes, CalendarRecurrence.FromArgs(root), remind);
        return Task.FromResult<ToolResult>($"Created event '{title}' [{id}] ({start:g} - {end:g}).");
    }
}

internal sealed class CreateReminder : Tool
{
    internal override string Name => "create_reminder";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "create_reminder",
            description = "Schedule a reminder. When trigger_time arrives, ARI runs `prompt` through a real turn (briefed by `context`) and reaches out to the owner — it is not a canned message, so write `prompt` as a complete instruction for whoever handles it then (your future self, with none of this conversation in front of it): who to message, what to say or ask, and anything to do first. Never a bare to-do or a third-person note (\"he wants to talk about X\") — say what the message must do (\"Tell the owner it's time to talk about X and ask if now works\"). For a clock time or a day (\"at 6pm\", \"tomorrow morning\") call get_time FIRST: a wrong date means the reminder either never fires or fires immediately. A trigger_time in the past is rejected.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    title        = new { type = "string", description = "Short name for the reminder, e.g. \"Check the post\"." },
                    trigger_time = new { type = "string", description = "When it fires. For any delay write it as they said it, e.g. \"in 20 minutes\" or \"in 3 hours\"; otherwise a local ISO date/time with no time zone, e.g. 2026-01-31T18:00." },
                    prompt       = new { type = "string", description = "A complete instruction for the turn that runs when this fires, which won't see this conversation: what to tell or ask the owner, in so many words, and anything to do first. E.g. \"Tell the owner it's 5pm and time for the call they planned; ask if they're ready.\" Not a to-do or a note about them." },
                    context      = new { type = "string", description = "Optional background the next turn needs to do it well (why it matters, what was agreed), written for that turn, not for the owner." },
                    notes        = new { type = "string", description = "Optional free-text detail, not shown to the owner." },
                    reach_by     = new { type = "string", @enum = ReachBy.Options, description = ReachBy.Describe("'call' rings them even at night, so only when they asked to be called or agreed it must not be missed.") },
                    where        = new { type = "string", @enum = new[] { ReminderPlace.THIS_CHAT, ReminderPlace.NEW_CHAT }, description = "Where it comes back. 'this_chat' when it carries on from what you're talking about here; 'new_chat' when it stands on its own (take the bins out, a birthday) or repeats. If they say which, do that." },
                    repeat          = new { type = "string", @enum = new[] { "none", "daily", "weekly", "monthly", "yearly" }, description = "How this repeats. 'none' (default) never repeats." },
                    repeat_interval = new { type = "integer", description = "Repeat every N units of `repeat` (e.g. 2 with 'weekly' = every 2 weeks). Defaults to 1." },
                    repeat_days     = new { type = "array", items = new { type = "string", @enum = new[] { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" } }, description = "Only for 'weekly': which days it lands on, e.g. every weekday = [Monday..Friday]." },
                    repeat_until    = new { type = "string", description = "Optional ISO date/time — the recurrence stops after this point." },
                    repeat_count    = new { type = "integer", description = "Optional — the recurrence stops after this many occurrences." },
                },
                required = new[] { "title", "trigger_time", "prompt", "reach_by", "where" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (Modules.Calendar is not { } calendar)
            return Task.FromResult<ToolResult>("The calendar isn't available right now.");
        JsonElement root = ToolArgs.Parse(argsJson);

        string title = ToolArgs.Str(root, "title");
        string prompt = ToolArgs.Str(root, "prompt");
        if (title.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'title' is required.");
        if (prompt.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'prompt' is required.");
        if (!ToolArgs.TryDelay(root, "trigger_time", out DateTime triggerTime) && !ToolArgs.TryDateTime(root, "trigger_time", out triggerTime))
            return Task.FromResult<ToolResult>("Error: 'trigger_time' must be a delay like \"in 20 minutes\" or a valid ISO date/time.");
        // A past trigger time almost always means the date was miscalculated.
        if (triggerTime <= DateTime.Now)
            return Task.FromResult<ToolResult>($"Error: trigger_time ({triggerTime:g}) is in the past — the current date/time is {DateTime.Now:g}. Call get_time and recompute.");
        string? context = root.TryGetProperty("context", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        string? notes = root.TryGetProperty("notes", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;

        bool newChat = ToolArgs.Str(root, "where") == ReminderPlace.NEW_CHAT;
        if (Agent.CurrentThreadKey.Value is { Length: > 0 } from)
            context = new ReminderPlace(from, newChat, Slept: false).Tag(context);
        string reach = ReminderAsk.WantsCall(CallerThread()) ? ReachBy.CALL : ToolArgs.Str(root, "reach_by");
        context = ReachBy.Tag(context, reach);
        long id = calendar.CreateReminder(title, triggerTime, prompt, context, notes, CalendarRecurrence.FromArgs(root));
        return Task.FromResult<ToolResult>($"Created reminder '{title}' [{id}] for {triggerTime:g}{(reach == ReachBy.CALL ? ", by calling them" : reach == ReachBy.DISCORD ? ", on Discord" : newChat ? ", in a new chat" : ", in this chat")}.");
    }

    private static Thread? CallerThread() =>
        Agent.CurrentThreadKey.Value is { } key && Modules.Llm is LLMModule llm && llm.Threads.TryGetValue(key, out Thread? thread) ? thread : null;
}

internal sealed class ListEvents : Tool
{
    internal override string     Name   => "list_events";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "list_events",
            description = "List calendar events and reminders in a window around today. Positive days looks forward (e.g. 7 = the next week), negative looks backward (e.g. -7 = the last week).",
            parameters  = new
            {
                type       = "object",
                properties = new { days = new { type = "integer", description = "How many days to look, and in which direction (sign). Required." } },
                required   = new[] { "days" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (Modules.Calendar is not { } calendar)
            return Task.FromResult<ToolResult>("The calendar isn't available right now.");
        JsonElement root = ToolArgs.Parse(argsJson);
        if (!root.TryGetProperty("days", out JsonElement d) || d.ValueKind != JsonValueKind.Number)
            return Task.FromResult<ToolResult>("Error: 'days' is required.");

        int days = d.GetInt32();
        IEnumerable<string> lines = calendar.ListEvents(days).Select(e => e.IsWholeDay
                ? $"[{e.Id}] {e.Title} — {e.Start:d} (all day)"
                : $"[{e.Id}] {e.Title} — {e.Start:g} to {e.End:g}")
            .Concat(calendar.ListReminders(days).Select(r => $"[{r.Id}] Reminder: {r.Title} — {r.TriggerTime:g}"));
        string list = string.Join("\n", lines);
        return Task.FromResult<ToolResult>(list.Length > 0 ? list : "No events or reminders in that window.");
    }
}

internal sealed class DeleteEntry : Tool
{
    internal override string Name => "delete_entry";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "delete_entry",
            description = "Permanently delete a calendar event or reminder by id (from list_events, or the id returned by create_event/create_reminder).",
            parameters  = new
            {
                type       = "object",
                properties = new { id = new { type = "integer", description = "The entry's id." } },
                required   = new[] { "id" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (Modules.Calendar is not { } calendar)
            return Task.FromResult<ToolResult>("The calendar isn't available right now.");
        JsonElement root = ToolArgs.Parse(argsJson);
        if (!root.TryGetProperty("id", out JsonElement i) || i.ValueKind != JsonValueKind.Number)
            return Task.FromResult<ToolResult>("Error: 'id' is required.");

        return Task.FromResult<ToolResult>(calendar.DeleteEntry(i.GetInt64()) ? "Deleted." : "No entry with that id.");
    }
}

internal static class ToolArgs
{
    internal static JsonElement Parse(string argsJson)
    {
        try { return JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement; }
        catch { return JsonDocument.Parse("{}").RootElement; }
    }

    internal static string Str(JsonElement el, string prop, string fallback = "")
        => el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback).Trim() : fallback;

    private static readonly Regex delay = new(@"^\W*(?:in\s+|\+)?(?<n>\d+(?:\.\d+)?|an?|one)\s*(?<unit>m|mins?|minutes?|h|hrs?|hours?|days?|weeks?)(?:\s+(?:from now|time))?\W*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "in 20 minutes": worked out here, as models get the sum wrong.
    internal static bool TryDelay(JsonElement el, string prop, out DateTime value)
    {
        value = default;
        Match m = delay.Match(Str(el, prop));
        if (!m.Success)
            return false;
        double n = double.TryParse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture, out double parsed) ? parsed : 1;
        double minutes = n * char.ToLowerInvariant(m.Groups["unit"].Value[0]) switch { 'm' => 1, 'h' => 60, 'd' => 1440, _ => 10080 };
        if (minutes is <= 0 or > 5_256_000)
            return false;
        value = DateTime.Now.AddMinutes(minutes);
        return true;
    }

    internal static bool TryDateTime(JsonElement el, string prop, out DateTime value)
    {
        value = default;
        return el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String
            && DateTime.TryParse(v.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out value);
    }
}
