using System.Text.Json;
using ARI.Common;

namespace ARI.Calendar;

// The calendar's secretary: once a day she mentions the week's all-day events that need preparing for (a card, packing),
// each occurrence once.
internal sealed class LookAhead(string persistentDataDir)
{
    private const int MENTIONED_KEPT = 200;

    private static readonly JsonSerializerOptions writeOptions = new() { WriteIndented = true };

    private string StateFile => Path.Combine(persistentDataDir, "LookAhead.json");

    public sealed class State
    {
        public bool Enabled { get; set; } = true;
        public int Hour { get; set; } = 9;
        public int Days { get; set; } = 7;
        public string? LastDay { get; set; }
        // "eventId@start" keys.
        public List<string> Mentioned { get; set; } = new();
    }

    public State Load()
    {
        try { return File.Exists(StateFile) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile)) ?? new() : new(); }
        catch { return new(); }
    }

    public void Save(State state)
    {
        if (state.Mentioned.Count > MENTIONED_KEPT)
            state.Mentioned.RemoveRange(0, state.Mentioned.Count - MENTIONED_KEPT);
        File.WriteAllText(StateFile, JsonSerializer.Serialize(state, writeOptions));
    }

    // Called every minute by the reminder loop, so it returns at once until the day's look is due.
    public async Task Check(Func<DateTime, DateTime, IReadOnlyList<CalendarEventSummary>> eventsIn, CancellationToken ct)
    {
        if (Modules.Llm is not { } llm)
            return;
        State state = Load();
        DateTime now = DateTime.Now;
        string today = now.ToString("yyyy-MM-dd");
        if (!state.Enabled || state.LastDay == today || now.Hour < state.Hour || !llm.IsIdle)
            return;

        state.LastDay = today;
        List<CalendarEventSummary> coming = eventsIn(now.Date.AddDays(1), now.Date.AddDays(state.Days + 1))
            .Where(e => e.IsWholeDay && e.RemindBeforeMinutes is null && !state.Mentioned.Contains(Key(e)))
            .OrderBy(e => e.Start).ToList();
        if (coming.Count == 0)
        {
            Save(state);
            return;
        }

        state.Mentioned.AddRange(coming.Select(Key));
        Save(state);

        string list = string.Join("\n", coming.Select(e => $"- {e.Title}: {e.Start:dddd d MMMM} ({(int)(e.Start.Date - now.Date).TotalDays} days){(string.IsNullOrWhiteSpace(e.Notes) ? "" : $" — {e.Notes}")}"));
        string prompt = $"You're looking over the owner's week like a good secretary. These are coming up and nothing has been said about them yet:\n{list}" +
                        "\n\nSend one short message: for each one that needs something done beforehand (a card or a present for a birthday, booking, packing, " +
                        "paperwork for a deadline), say what and by when. Skip anything that needs no preparation. Offer to set a reminder. Don't list what needs nothing.";
        await llm.FireReminderAsync(prompt, list, "Coming up", ct);
    }

    private static string Key(CalendarEventSummary e) => $"{e.Id}@{e.Start:yyyy-MM-dd}";
}
