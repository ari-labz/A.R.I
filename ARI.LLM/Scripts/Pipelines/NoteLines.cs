using System.Text;
using System.Text.RegularExpressions;
using ARI.BrainVault;

namespace ARI.LLM;

/// <summary>The numbered note lines Recall has been shown in one conversation. Recall answers with line numbers and the lines
/// are copied from here word for word, so nothing is retyped (the slowest part of a spoken turn) or reworded on the way.</summary>
internal sealed class NoteLines
{
    private sealed record Numbered(int Id, string Title, string Content, string[] Lines);

    private readonly List<Numbered> notes = [];
    private HashSet<(int Note, int Line)> shown = [];
    private HashSet<(int Note, int Line)> pinned = [];

    private const int WHOLE_NOTE_CHARS = 1400;
    private const int LONG_NOTE_CHARS  = 1800;
    private const int OPENING_LINES    = 3;
    // It sometimes lists nearly every line of a note, whatever was asked, and she has to read them all before she can answer.
    private const int MAX_ANSWER_CHARS = 3000;

    /// <summary>What was put in front of Recall for the message being spoken now, one entry each time. Only ever added to, so what
    /// was already read stays read.</summary>
    public List<string> LaidOut { get; } = [];
    private readonly HashSet<string> searched = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Notes what was searched for. False when none of it is new for this message.</summary>
    public bool SearchFor(IReadOnlyList<string> terms)
    {
        LastTerms = terms;
        int before = searched.Count;
        searched.UnionWith(terms);
        return searched.Count > before;
    }
    public IReadOnlyList<string> LastTerms { get; private set; } = [];
    public int LaidOutChars => LaidOut.Sum(t => t.Length);

    /// <summary>Back to what is always in view. Every message starts here: carried over, the notes of earlier ones filled the window, and the
    /// whole of it was read again each time it moved on.</summary>
    public void StartOver()
    {
        shown = [.. pinned];
        LaidOut.Clear();
        searched.Clear();
    }

    /// <summary>What has been shown so far sits in the opening context and never scrolls away.</summary>
    public void Pin() => pinned = [.. shown];

    private Numbered Register(Note note) => Register(note.Title, note.Content);

    private Numbered Register(string title, string content)
    {
        if (notes.LastOrDefault(n => n.Title == title) is { } known && known.Content == content)
            return known;
        Numbered added = new(notes.Count + 1, title, content, content.Replace("\r", "").Split('\n'));
        notes.Add(added);
        return added;
    }

    /// <summary>The whole of a note Recall opened itself.</summary>
    public string ShowAll(Note note) => Show(Register(note), null);

    /// <summary>How much each word says about a note: one found in nearly every candidate ("day") says little, one in a single note a lot.</summary>
    public static Dictionary<Regex, double> Weigh(IEnumerable<string> terms, IReadOnlyCollection<Note> candidates) =>
        terms.Select(t => new Regex($@"(?<!\w){Regex.Escape(t)}", RegexOptions.IgnoreCase))
             .ToDictionary(r => r, r => Math.Log(1 + (double)candidates.Count / (1 + candidates.Count(n => r.IsMatch(n.Content)))));

    /// <summary>A short note whole; from a long one, its opening and the lines that best fit what was said. Sensitive lines are only
    /// counted, so they come up when Recall opens the note for them and never because a word matched. Null when nothing is left to show.</summary>
    public string? ShowRelevant(Note note, Dictionary<Regex, double> terms)
    {
        Numbered n = Register(note);
        SortedSet<int> open = new(Enumerable.Range(0, n.Lines.Length).Where(i => !scaffolding.IsMatch(n.Lines[i]) && !Sensitive(n, i)));
        if (open.All(i => n.Lines[i].StartsWith('#')) || note.SensitivityNotice.Length > 0)
            return null;
        if (n.Content.Length <= WHOLE_NOTE_CHARS)
            return Show(n, open);
        List<(int Line, double Score)> ranked = n.Lines
            .Select((text, i) => (Line: i, Score: terms.Sum(t => t.Key.IsMatch(text) ? t.Value : 0)))
            .Where(l => l.Score > 0 && open.Contains(l.Line)).OrderByDescending(l => l.Score).ThenBy(l => l.Line).ToList();
        SortedSet<int> pick = new(open.Take(OPENING_LINES));
        int chars = pick.Sum(i => n.Lines[i].Length);
        foreach ((int line, _) in ranked)
        {
            if (chars >= LONG_NOTE_CHARS)
                break;
            // With the heading it sits under, without which a line can mean something else.
            int heading = Enumerable.Range(0, line + 1).Reverse().FirstOrDefault(i => n.Lines[i].StartsWith('#'), line);
            foreach (int i in new[] { heading, line })
                if (pick.Add(i))
                    chars += n.Lines[i].Length;
        }
        return Show(n, pick);
    }

    // Index pages and dividers: links to other notes, which are offered by name anyway.
    private static readonly Regex scaffolding = new(@"^\s*(-{3,}|\*\*Parent:\*\*.*|(-\s*)?\[\[[^\]]*\]\]|##\s*(Directory|Members)\s*|>?)\s*$", RegexOptions.Compiled);

    private static bool Sensitive(Numbered n, int line)
    {
        for (int i = line; i >= 0 && n.Lines[i].TrimStart().StartsWith('>'); i--)
            if (n.Lines[i].Contains("[!", StringComparison.Ordinal))
                return n.Lines[i].Contains("[!sensitive]", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private string Show(Numbered n, SortedSet<int>? only)
    {
        StringBuilder text = new();
        int fresh = 0, hidden = 0;
        for (int i = 0; i < n.Lines.Length; i++)
        {
            if (scaffolding.IsMatch(n.Lines[i]))
                continue;
            if (only?.Contains(i) == false && !shown.Contains((n.Id, i)))
            {
                hidden++;
                continue;
            }
            if (!shown.Add((n.Id, i)))
                continue;
            fresh++;
            text.Append(i + 1).Append(": ").AppendLine(n.Lines[i].Trim());
        }
        string more = hidden > 0 ? $"({hidden} more lines: OPEN: {n.Title})\n" : "";
        return fresh == 0 ? $"N{n.Id} {n.Title} (lines shown above)\n" : $"N{n.Id} {n.Title}\n{text}{more}";
    }

    // "N3:1-4, 7", and the ways it gets written instead: no colon, or the note's title in between.
    private static readonly Regex pointer = new(@"\bN(?<note>\d+)\b(?:\s*:?\s*(?<lines>\d+(?:\s*[-–]\s*\d+)?(?:\s*,\s*\d+(?:\s*[-–]\s*\d+)?)*))?", RegexOptions.Compiled);
    private static readonly Regex request = new(@"^\W*OPEN:\s*(?<what>.+)$", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>The notes or words it asked to see more of.</summary>
    public static List<string> Requests(string answer) =>
        request.Matches(answer).SelectMany(m => m.Groups["what"].Value.Split(';')).Select(w => w.Trim().Trim('"', '.', '[', ']')).Where(w => w.Length > 1).Distinct().ToList();

    /// <summary>How many lines an answer points at.</summary>
    public static int LinesIn(string answer) => pointer.Matches(answer).SelectMany(m => m.Groups["lines"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        .Sum(r => r.Split('-', '–') is [var a, var b] && int.TryParse(a, out int from) && int.TryParse(b, out int to) ? Math.Max(1, to - from + 1) : 1);

    /// <summary>The title behind a bare note number, which it sometimes asks for instead.</summary>
    public string TitleOf(string asked) =>
        Regex.Match(asked, @"^N(\d+)\b") is { Success: true } m && notes.FirstOrDefault(n => n.Id == int.Parse(m.Groups[1].Value)) is { } note ? note.Title : asked;

    /// <summary>The lines an answer points at, as the block ARI reads, without those she still has in front of her. Null when it points at nothing.</summary>
    public string? Expand(string answer, Func<string, bool> alreadyHas)
    {
        answer = request.Replace(answer, "");
        // Where a title is given it is right more often than the number beside it. Longest first: one title can begin another.
        foreach (Numbered n in notes.OrderByDescending(n => n.Title.Length).ThenByDescending(n => n.Id))
            answer = Regex.Replace(answer, $@"\bN\d+\s+{Regex.Escape(n.Title)}(?!\w)", $"N{n.Id} ", RegexOptions.IgnoreCase);

        StringBuilder block = new();
        bool pointed = false;
        int room = MAX_ANSWER_CHARS;
        foreach (IGrouping<int, Match> group in pointer.Matches(answer).GroupBy(m => int.TryParse(m.Groups["note"].Value, out int id) ? id : 0))
        {
            if (notes.FirstOrDefault(n => n.Id == group.Key) is not { } note)
                continue;
            pointed = true;
            SortedSet<int> wanted = [];
            // Only named, so everything shown of it.
            if (group.All(m => !m.Groups["lines"].Success))
                wanted.UnionWith(Enumerable.Range(0, note.Lines.Length));
            foreach (string range in group.Where(m => m.Groups["lines"].Success).SelectMany(m => m.Groups["lines"].Value.Split(',')))
            {
                string[] ends = range.Split('-', '–');
                if (!int.TryParse(ends[0], out int from) || !int.TryParse(ends[^1], out int to))
                    continue;
                for (int i = Math.Max(1, from); i <= Math.Min(to, note.Lines.Length); i++)
                    wanted.Add(i - 1);
            }
            List<string> lines = [];
            foreach (string line in wanted.Where(i => shown.Contains((note.Id, i))).Select(i => Plain(note, i)).Where(l => !alreadyHas(l)))
            {
                if ((room -= line.Length) < 0)
                    break;
                lines.Add(line);
            }
            if (lines.Count > 0)
                block.Append("From \"").Append(note.Title).AppendLine("\":").AppendLine(string.Join("\n", lines)).AppendLine();
        }
        if (!pointed)
            return null;
        if (block.Length == 0)
            return Agent.NOTHING_NEW;
        return block.ToString().TrimEnd();
    }

    // A hunch inside a callout is only marked on the callout's first line.
    private static string Plain(Numbered note, int line)
    {
        string text = note.Lines[line].Trim();
        if (!text.StartsWith('>') || text.Contains("[!ari-thought]"))
            return text;
        for (int i = line - 1; i >= 0 && note.Lines[i].TrimStart().StartsWith('>'); i--)
            if (note.Lines[i].Contains("[!ari-thought]"))
                return text + " (a thought of yours, not a fact)";
        return text;
    }
}
