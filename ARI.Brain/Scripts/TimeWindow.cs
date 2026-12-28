using System.Globalization;
using System.Text.RegularExpressions;

namespace ARI.BrainVault;

// The stretch of days a message asks about ("yesterday", "last week", "in March", "3 days ago"), so recall can look at
// what happened then instead of hoping the words match. Null when the message names no time.
public readonly record struct TimeWindow(DateOnly From, DateOnly To)
{
    private const RegexOptions OPTS = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    private static readonly string[] months = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames.Where(m => m.Length > 0).ToArray();
    private static readonly string monthAlt = string.Join("|", months.Select(m => $"{m}|{m[..3]}"));
    private static readonly string dayAlt = "monday|tuesday|wednesday|thursday|friday|saturday|sunday";

    private static readonly Regex agoRe = new(@"\b(\d+|a|an|one|two|three|four|five|six|seven|couple of|few)\s+(day|week|month|year)s?\s+ago\b", OPTS);
    private static readonly Regex lastRe = new(@"\b(last|this|past)\s+(night|week|weekend|month|year|few days|couple of days)\b", OPTS);
    private static readonly Regex dayMonthRe = new($@"\b(\d{{1,2}})(?:st|nd|rd|th)?\s+(?:of\s+)?({monthAlt})\b(?:\s+(\d{{4}}))?", OPTS);
    private static readonly Regex monthDayRe = new($@"\b({monthAlt})\s+(\d{{1,2}})(?:st|nd|rd|th)?\b(?:,?\s+(\d{{4}}))?", OPTS);
    private static readonly Regex monthRe = new($@"\b(?:in|during|since|back in|from|last)\s+({monthAlt})\b(?:\s+(\d{{4}}))?", OPTS);
    private static readonly Regex weekdayRe = new($@"\b(?:on|last|this past)\s+({dayAlt})\b", OPTS);
    private static readonly Regex isoRe = new(@"\b(\d{4})-(\d{2})-(\d{2})\b", OPTS);

    public int Days => To.DayNumber - From.DayNumber + 1;
    public bool Contains(DateOnly day) => day >= From && day <= To;
    public bool Overlaps(DateOnly from, DateOnly to) => from <= To && to >= From;

    // 1 inside the window, falling to 0 a window's length away on either side.
    public double Closeness(DateOnly from, DateOnly to)
    {
        if (Overlaps(from, to))
            return 1;
        int gap = to < From ? From.DayNumber - to.DayNumber : from.DayNumber - To.DayNumber;
        return Math.Max(0, 1 - gap / (double)Math.Max(Days, 7));
    }

    public static TimeWindow? Parse(string text, DateOnly today)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        string t = text.ToLowerInvariant();

        Match iso = isoRe.Match(t);
        if (iso.Success && DateOnly.TryParseExact(iso.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly isoDay))
            return new(isoDay, isoDay);

        if (Regex.IsMatch(t, @"\byesterday\b|\blast night\b"))
            return Day(today.AddDays(-1));
        if (Regex.IsMatch(t, @"\b(earlier )?today\b|\bthis morning\b|\bthis afternoon\b|\btonight\b"))
            return Day(today);
        if (Regex.IsMatch(t, @"\bday before yesterday\b"))
            return Day(today.AddDays(-2));

        Match ago = agoRe.Match(t);
        if (ago.Success)
        {
            int n = Number(ago.Groups[1].Value);
            return ago.Groups[2].Value.ToLowerInvariant() switch
            {
                "day"   => Around(today.AddDays(-n), 1),
                "week"  => Around(today.AddDays(-7 * n), 3),
                "month" => Around(today.AddMonths(-n), 10),
                _       => Around(today.AddYears(-n), 60),
            };
        }

        Match dm = dayMonthRe.Match(t);
        if (dm.Success && MonthDay(Month(dm.Groups[2].Value), int.Parse(dm.Groups[1].Value), dm.Groups[3].Value, today) is { } d1)
            return Day(d1);
        Match md = monthDayRe.Match(t);
        if (md.Success && MonthDay(Month(md.Groups[1].Value), int.Parse(md.Groups[2].Value), md.Groups[3].Value, today) is { } d2)
            return Day(d2);

        Match last = lastRe.Match(t);
        if (last.Success)
        {
            bool previous = last.Groups[1].Value.ToLowerInvariant() is "last";
            switch (last.Groups[2].Value.ToLowerInvariant())
            {
                case "night": return Day(today.AddDays(-1));
                case "few days":
                case "couple of days": return new(today.AddDays(-4), today);
                case "weekend":
                {
                    DateOnly sat = today.AddDays(-(((int)today.DayOfWeek + 1) % 7));
                    if (previous && sat.AddDays(1) >= today)
                        sat = sat.AddDays(-7);
                    return new(sat, sat.AddDays(1));
                }
                case "week":
                {
                    DateOnly monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
                    return previous ? new(monday.AddDays(-7), monday.AddDays(-1)) : last.Groups[1].Value == "past" ? new(today.AddDays(-7), today) : new(monday, today);
                }
                case "month":
                {
                    DateOnly first = new(today.Year, today.Month, 1);
                    return previous ? new(first.AddMonths(-1), first.AddDays(-1)) : last.Groups[1].Value == "past" ? new(today.AddDays(-30), today) : new(first, today);
                }
                case "year":
                {
                    DateOnly jan = new(today.Year, 1, 1);
                    return previous ? new(jan.AddYears(-1), jan.AddDays(-1)) : last.Groups[1].Value == "past" ? new(today.AddDays(-365), today) : new(jan, today);
                }
            }
        }

        Match mo = monthRe.Match(t);
        if (mo.Success)
        {
            int month = Month(mo.Groups[1].Value);
            int year = mo.Groups[2].Success && mo.Groups[2].Value.Length > 0 ? int.Parse(mo.Groups[2].Value) : (month > today.Month ? today.Year - 1 : today.Year);
            DateOnly first = new(year, month, 1);
            return new(first, first.AddMonths(1).AddDays(-1));
        }

        Match wd = weekdayRe.Match(t);
        if (wd.Success)
        {
            DayOfWeek want = Enum.Parse<DayOfWeek>(wd.Groups[1].Value, ignoreCase: true);
            int back = ((int)today.DayOfWeek - (int)want + 7) % 7;
            return Day(today.AddDays(back == 0 ? -7 : -back));
        }

        if (Regex.IsMatch(t, @"\brecently\b|\blately\b|\bthe other day\b"))
            return new(today.AddDays(-14), today);
        return null;
    }

    private static TimeWindow Day(DateOnly d) => new(d, d);
    private static TimeWindow Around(DateOnly d, int slack) => new(d.AddDays(-slack), d.AddDays(slack));
    private static int Month(string name) => Array.FindIndex(months, m => m.StartsWith(name[..3], StringComparison.OrdinalIgnoreCase)) + 1;

    // A date with no year is the most recent one that isn't in the future.
    private static DateOnly? MonthDay(int month, int day, string year, DateOnly today)
    {
        int y = year.Length > 0 ? int.Parse(year) : today.Year;
        if (month < 1 || day < 1 || day > DateTime.DaysInMonth(y, month))
            return null;
        DateOnly d = new(y, month, day);
        return year.Length == 0 && d > today ? d.AddYears(-1) : d;
    }

    private static int Number(string word) => word.ToLowerInvariant() switch
    {
        "a" or "an" or "one" => 1, "two" or "couple of" => 2, "three" or "few" => 3, "four" => 4, "five" => 5, "six" => 6, "seven" => 7,
        _ => int.TryParse(word, out int n) ? n : 1,
    };
}
