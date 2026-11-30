namespace ARI.Calendar;

// Only context for Ari (working hours, a birthday, a trip): she never acts on one by herself, which is what a Reminder is for.
public sealed class Event : CalendarEntry
{
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public bool IsWholeDay { get; set; }
    public int? RemindBeforeMinutes { get; set; }

    public bool SpansMultipleDays => Start.Date != End.Date;

    public Event(string title, DateTime start, DateTime end, bool isWholeDay, string? notes = null, RecurrenceRule? recurrence = null, int? remindBeforeMinutes = null)
        : base(title, notes, recurrence ?? RecurrenceRule.None)
    {
        RemindBeforeMinutes = remindBeforeMinutes;
        Start = start;
        End = end;
        IsWholeDay = isWholeDay;
    }

    public bool IsActiveOn(DateTime day) => day.Date >= Start.Date && day.Date <= End.Date;
}
