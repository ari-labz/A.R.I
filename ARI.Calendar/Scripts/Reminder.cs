namespace ARI.Calendar;

// Runs Prompt through a real agent turn when due, so the message is always freshly written, never a stored one.
public sealed class Reminder : CalendarEntry
{
    public DateTime TriggerTime { get; set; }
    public string Prompt { get; set; }
    public string? Context { get; set; }

    public DateTime? LastFired { get; set; }

    // Counts the first trigger as 1, which is what RecurrenceRule.Count is measured against.
    public int FiredCount { get; set; }

    public Reminder(string title, DateTime triggerTime, string prompt, string? context, string? notes = null, RecurrenceRule? recurrence = null)
        : base(title, notes, recurrence ?? RecurrenceRule.None)
    {
        TriggerTime = triggerTime;
        Prompt = prompt;
        Context = context;
    }

    public bool IsDue(DateTime now) => TriggerTime <= now;
}
