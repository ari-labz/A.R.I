using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.Calendar;

// Stored in SQLite rather than memory so it scales, and owns its reminder loop because there is no scheduler module to ride.
public sealed class CalendarModule : ICalendarModule, IDisposable
{
    // Walking a rule forward is cheap arithmetic, so a generous cap costs nothing while bounding a pathological rule.
    private const int MAX_OCCURRENCES_SCANNED = 3660;
    private const int HOURS_PER_DAY = 24;
    // Below this a heads-up counts in minutes rather than hours.
    private const int HOURS_FROM_MINUTES = 90;
    private static readonly TimeSpan reminderPollInterval = TimeSpan.FromMinutes(1);

    private readonly ILogger logger;
    private CancellationTokenSource? loopCts;
    private readonly LookAhead lookAhead;

    public CalendarModule(CalendarConfig config, string persistentDataDir, ILogger logger)
    {
        this.logger = logger;
        Database.Path = Path.Combine(persistentDataDir, "Calendar.db");
        Directory.CreateDirectory(persistentDataDir);
        lookAhead = new LookAhead(persistentDataDir);
        Database.EnsureSchema();
    }

    // Every minute is a handful of rows, and keeps each reminder within a minute of its time.
    public void Start()
    {
        loopCts = new CancellationTokenSource();
        _ = ReminderLoopAsync(loopCts.Token);
    }

    private async Task ReminderLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CheckDueReminders(ct);
                await CheckEventReminders(ct);
                await lookAhead.Check(ListEventsInRange, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { logger.LogError(ex, "[Calendar] Reminder loop error."); }

            try { await Task.Delay(reminderPollInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    public void Dispose()
    {
        loopCts?.Cancel();
        loopCts?.Dispose();
    }

    /// ##########################
    ///     ICalendarModule
    /// ##########################
    public long CreateEvent(string title, DateTime start, DateTime end, bool isWholeDay, string? notes, Recurrence? recurrence, int? remindBeforeMinutes = null)
    {
        Event calendarEvent = new(title, start, end, isWholeDay, notes, RecurrenceRule.From(recurrence), remindBeforeMinutes is > 0 ? remindBeforeMinutes : null);
        long id = Database.InsertEvent(calendarEvent);
        logger.LogInformation("[Calendar] Created event '{Title}' ({Start:u} - {End:u}).", title, start, end);
        return id;
    }

    public long CreateReminder(string title, DateTime triggerTime, string prompt, string? context, string? notes, Recurrence? recurrence)
    {
        Reminder reminder = new(title, triggerTime, prompt, context, notes, RecurrenceRule.From(recurrence));
        long id = Database.InsertReminder(reminder);
        logger.LogInformation("[Calendar] Created reminder '{Title}' for {TriggerTime:u}.", title, triggerTime);
        return id;
    }

    public IReadOnlyList<CalendarEventSummary> ListEvents(int days)
    {
        (DateTime rangeStart, DateTime rangeEnd) = TodayWindow(days);
        return ListEventsInRange(rangeStart, rangeEnd);
    }

    public IReadOnlyList<ReminderSummary> ListReminders(int days)
    {
        (DateTime rangeStart, DateTime rangeEnd) = TodayWindow(days);
        return ListRemindersInRange(rangeStart, rangeEnd);
    }

    public IReadOnlyList<CalendarEventSummary> ListEventsInRange(DateTime start, DateTime end)
    {
        List<CalendarEventSummary> results = new();
        foreach (Event calendarEvent in Database.AllEvents())
            results.AddRange(OccurrencesInRange(calendarEvent, start, end));
        return results.OrderBy(e => e.Start).ToList();
    }

    public IReadOnlyList<ReminderSummary> ListRemindersInRange(DateTime start, DateTime end) =>
        Database.AllReminders()
            .Where(r => r.TriggerTime >= start && r.TriggerTime < end)
            .OrderBy(r => r.TriggerTime)
            .Select(ToInfo)
            .ToList();

    private static (DateTime Start, DateTime End) TodayWindow(int days)
    {
        DateTime today = DateTime.Now.Date;
        return days >= 0 ? (today, today.AddDays(days)) : (today.AddDays(days), today);
    }

    public CalendarEventSummary? GetEvent(long id)
    {
        Event? calendarEvent = Database.EventById(id);
        return calendarEvent is null ? null : ToInfo(calendarEvent, calendarEvent.Start, calendarEvent.End);
    }

    public ReminderSummary? GetReminder(long id)
    {
        Reminder? reminder = Database.ReminderById(id);
        return reminder is null ? null : ToInfo(reminder);
    }

    public bool UpdateEvent(long id, string title, DateTime start, DateTime end, bool isWholeDay, string? notes, Recurrence? recurrence, int? remindBeforeMinutes = null)
    {
        Event? existing = Database.EventById(id);
        if (existing is null)
            return false;
        Event updated = new(title, start, end, isWholeDay, notes, RecurrenceRule.From(recurrence), remindBeforeMinutes is > 0 ? remindBeforeMinutes : null) { Id = id };
        Database.UpdateEvent(updated);
        return true;
    }

    public bool UpdateReminder(long id, string title, DateTime triggerTime, string prompt, string? context, string? notes, Recurrence? recurrence)
    {
        Reminder? existing = Database.ReminderById(id);
        if (existing is null)
            return false;
        Reminder updated = new(title, triggerTime, prompt, context, notes, RecurrenceRule.From(recurrence))
            { Id = id, LastFired = existing.LastFired, FiredCount = existing.FiredCount };
        Database.UpdateReminder(updated);
        return true;
    }

    public bool DeleteEntry(long id) => Database.Delete(id);
    /// ##########################


    /// ##########################
    ///     Context injection
    /// ##########################
    /// ##########################


    /// ##########################
    ///     Reminder firing
    /// ##########################
    private async Task CheckEventReminders(CancellationToken ct)
    {
        if (Modules.Llm is null)
            return;
        DateTime now = DateTime.Now;
        foreach (Event calendarEvent in Database.AllEvents().Where(x => x.RemindBeforeMinutes is > 0))
        {
            TimeSpan lead = TimeSpan.FromMinutes(calendarEvent.RemindBeforeMinutes!.Value);
            foreach (CalendarEventSummary occurrence in OccurrencesInRange(calendarEvent, now, now + lead + TimeSpan.FromMinutes(1)))
            {
                // Already started, or not yet within the lead time.
                if (occurrence.Start <= now || occurrence.Start - lead > now)
                    continue;
                string key = occurrence.Start.ToString("o");
                if (Database.LastRemindedStart(calendarEvent.Id) == key)
                    continue;
                Database.MarkEventReminded(calendarEvent.Id, key);
                string when = occurrence.IsWholeDay ? "today" : $"at {occurrence.Start:t}";
                string prompt = $"Give the owner a short heads-up that \"{calendarEvent.Title}\" starts {when}, about {Describe(occurrence.Start - now)} from now. Plain and brief; add anything from the event's notes only if it helps." +
                                (lead >= TimeSpan.FromDays(1) ? " If it needs something done beforehand (a card or a present for a birthday, booking, packing), say what, like a good secretary would." : "");
                try { await Modules.Llm.FireReminderAsync(prompt, calendarEvent.Notes ?? string.Empty, calendarEvent.Title, ct); }
                catch (Exception ex) { logger.LogError(ex, "[Calendar] Heads-up for '{Title}' failed.", calendarEvent.Title); }
                logger.LogInformation("[Calendar] Heads-up sent for '{Title}' ({Start:u}).", calendarEvent.Title, occurrence.Start);
            }
        }
    }

    private static string Describe(TimeSpan span)
    {
        if (span.TotalHours >= HOURS_PER_DAY)
            return $"{Math.Round(span.TotalDays)} day(s)";
        if (span.TotalMinutes >= HOURS_FROM_MINUTES)
            return $"{Math.Round(span.TotalHours)} hour(s)";
        return $"{Math.Max(1, (int)Math.Round(span.TotalMinutes))} minute(s)";
    }

    public async Task CheckDueReminders(CancellationToken ct)
    {
        List<Reminder> due = Database.AllReminders().Where(r => r.IsDue(DateTime.Now)).ToList();
        foreach (Reminder reminder in due)
        {
            if (ct.IsCancellationRequested)
                break;
            try { await FireReminder(reminder, ct); }
            catch (Exception ex) { logger.LogError(ex, "[Calendar] Reminder '{Title}' failed to fire.", reminder.Title); }
        }
    }

    private async Task FireReminder(Reminder reminder, CancellationToken ct)
    {
        if (Modules.Llm is null)
        {
            logger.LogWarning("[Calendar] Reminder '{Title}' is due but the LLM module isn't up yet — leaving it due.", reminder.Title);
            return;
        }

        await Modules.Llm.FireReminderAsync(reminder.Prompt, reminder.Context ?? string.Empty, reminder.Title, ct);

        int firedCount = reminder.FiredCount + 1;
        DateTime? next = reminder.Recurrence.NextOccurrence(reminder.TriggerTime, reminder.TriggerTime, firedCount);
        if (next is null)
            Database.Delete(reminder.Id);
        else
            Database.MarkReminderFired(reminder.Id, DateTime.Now, next, firedCount);

        logger.LogInformation("[Calendar] Reminder '{Title}' fired{Next}.", reminder.Title,
            next is DateTime n ? $"; next occurrence {n:u}" : " (final occurrence)");
    }
    /// ##########################


    /// ##########################
    ///     Recurrence expansion
    /// ##########################
    private static IEnumerable<CalendarEventSummary> OccurrencesInRange(Event calendarEvent, DateTime rangeStart, DateTime rangeEnd)
    {
        TimeSpan duration = calendarEvent.End - calendarEvent.Start;
        DateTime occurrenceStart = calendarEvent.Start;

        if (!calendarEvent.Recurrence.Repeats)
        {
            if (Overlaps(occurrenceStart, occurrenceStart + duration, rangeStart, rangeEnd))
                yield return ToInfo(calendarEvent, occurrenceStart, occurrenceStart + duration);
            yield break;
        }

        int occurrenceNumber = 1;
        while (occurrenceNumber <= MAX_OCCURRENCES_SCANNED && occurrenceStart < rangeEnd)
        {
            DateTime occurrenceEnd = occurrenceStart + duration;
            if (Overlaps(occurrenceStart, occurrenceEnd, rangeStart, rangeEnd))
                yield return ToInfo(calendarEvent, occurrenceStart, occurrenceEnd);

            DateTime? next = calendarEvent.Recurrence.NextOccurrence(occurrenceStart, occurrenceStart, occurrenceNumber);
            if (next is null)
                yield break;
            occurrenceStart = next.Value;
            occurrenceNumber++;
        }
    }

    private static bool Overlaps(DateTime aStart, DateTime aEnd, DateTime bStart, DateTime bEnd) => aStart < bEnd && aEnd >= bStart;

    private static CalendarEventSummary ToInfo(Event calendarEvent, DateTime start, DateTime end) =>
        new(calendarEvent.Id, calendarEvent.Title, calendarEvent.Notes, start, end, calendarEvent.IsWholeDay, calendarEvent.Recurrence.ToRecurrence(), calendarEvent.RemindBeforeMinutes);

    private static ReminderSummary ToInfo(Reminder reminder) =>
        new(reminder.Id, reminder.Title, reminder.Notes, reminder.TriggerTime, reminder.Prompt, reminder.Context, reminder.Recurrence.ToRecurrence());
    /// ##########################
}
