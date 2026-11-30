namespace ARI.Calendar;

// Both events and reminders can repeat, so recurrence lives here rather than on either.
public abstract class CalendarEntry
{
    public long Id { get; internal set; }
    public string Title { get; set; }
    public string? Notes { get; set; }
    public RecurrenceRule Recurrence { get; set; }

    protected CalendarEntry(string title, string? notes, RecurrenceRule recurrence)
    {
        Title = title;
        Notes = notes;
        Recurrence = recurrence;
    }
}
