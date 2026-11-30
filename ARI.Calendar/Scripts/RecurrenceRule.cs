using ARI.Common;

namespace ARI.Calendar;

// DaysOfWeek only applies to Weekly ("every weekday" is Weekly, Interval 1, Mon-Fri); Until and Count each end it, whichever comes first.
public sealed class RecurrenceRule
{
    private const int DAYS_PER_WEEK = 7;
    private const int WEEKLY_SEARCH_LIMIT_DAYS = DAYS_PER_WEEK * 8;

    public RecurrenceFrequency Frequency { get; init; } = RecurrenceFrequency.None;
    public int Interval { get; init; } = 1;
    public IReadOnlyList<DayOfWeek> DaysOfWeek { get; init; } = Array.Empty<DayOfWeek>();
    public DateTime? Until { get; init; }
    public int? Count { get; init; }

    public bool Repeats => Frequency != RecurrenceFrequency.None;

    public static RecurrenceRule None => new();

    public static RecurrenceRule From(Recurrence? recurrence) => recurrence is null
        ? None
        : new RecurrenceRule
        {
            Frequency = recurrence.Frequency,
            Interval = Math.Max(1, recurrence.Interval),
            DaysOfWeek = recurrence.DaysOfWeek ?? Array.Empty<DayOfWeek>(),
            Until = recurrence.Until,
            Count = recurrence.Count,
        };

    public Recurrence ToRecurrence() => new(Frequency, Interval, DaysOfWeek, Until, Count);

    // occurrencesSoFar counts the anchor itself as occurrence 1; null once the rule has run out.
    public DateTime? NextOccurrence(DateTime anchor, DateTime after, int occurrencesSoFar)
    {
        if (!Repeats)
            return null;
        if (Count is int count && occurrencesSoFar >= count)
            return null;

        DateTime candidate = Frequency == RecurrenceFrequency.Weekly && DaysOfWeek.Count > 0
            ? NextWeeklyOccurrence(anchor, after)
            : NextSimpleOccurrence(anchor, after);

        if (Until is DateTime until && candidate > until)
            return null;
        return candidate;
    }

    private DateTime NextSimpleOccurrence(DateTime anchor, DateTime after)
    {
        DateTime candidate = anchor;
        while (candidate <= after)
        {
            candidate = Frequency switch
            {
                RecurrenceFrequency.Daily => candidate.AddDays(Interval),
                RecurrenceFrequency.Weekly => candidate.AddDays(DAYS_PER_WEEK * Interval),
                RecurrenceFrequency.Monthly => candidate.AddMonths(Interval),
                RecurrenceFrequency.Yearly => candidate.AddYears(Interval),
                _ => after.AddTicks(1),
            };
        }
        return candidate;
    }

    // Interval is ignored here: "every 2 weeks on Mon/Wed" has no defined starting week, so every week is checked.
    private DateTime NextWeeklyOccurrence(DateTime anchor, DateTime after)
    {
        DateTime start = after < anchor ? anchor : after;
        for (int offset = 1; offset <= WEEKLY_SEARCH_LIMIT_DAYS; offset++)
        {
            DateTime candidate = start.AddDays(offset);
            if (DaysOfWeek.Contains(candidate.DayOfWeek))
                return candidate;
        }
        return start.AddDays(DAYS_PER_WEEK);
    }
}
