using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace ARI.BrainVault;

public class Note
{
    private const string TIMESTAMP_FORMAT = "yyyy-MM-ddTHH:mm:ssZ";
    private const int MAX_ERROR_SNIPPET_LENGTH = 200;
    private const string ORPHAN_HEADER = "## Ari's Thoughts (needs re-anchoring)";
    private const string CALLOUT_INDENT = "    ";

    private static readonly Regex frontmatterBlock = new(@"\A---\n(.*?)\n---\n", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex aliasesLine = new(@"^aliases: \[(.*)\]$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex keywordsLine = new(@"^keywords: \[(.*)\]$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex typeLine = new(@"^type: (.+)$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex sensitiveLine = new(@"^sensitive: true$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex createdLine = new(@"^created: (\S+)$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex updatedLine = new(@"^updated: (\S+)$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex confirmedLine = new(@"^confirmed: (\d+)$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex happenedLine = new(@"^happened: (\S+)$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex quotedValue = new(@"""((?:[^""\\]|\\.)*)""", RegexOptions.Compiled);

    private static readonly Regex thoughtHeader = new(@"^\s*>\s*\[!ari-thought\]\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex thoughtMeta = new(@"^\s*>\s*confidence:\s*([^·]+)·\s*([^·]+)·\s*kind:\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex listMarker = new(@"^[-*]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex orphanWrapper = new(@"^-?\s*Was anchored to: ""(.*)""$", RegexOptions.Compiled);

    internal readonly long id;

    public string Title { get; }
    public string Path { get; }
    public IReadOnlyList<string> Aliases { get; }
    public IReadOnlyList<string> Keywords { get; }

    public string Name => Path[..^".md".Length];
    public string Folder => Name.Contains('/') ? Name[..Name.LastIndexOf('/')] : string.Empty;

    // Content, Type and IsSensitive are read fresh from disk on every access, never held in memory.
    public string Content => Parse(File.ReadAllText(AbsolutePath)).Body;
    // Null for a leaf note.
    public string? Type => Parse(File.ReadAllText(AbsolutePath)).Type;
    // The whole note is private, not just a marked span within it.
    public bool IsSensitive => Parse(File.ReadAllText(AbsolutePath)).IsSensitive;

    // Frontmatter never reaches a model, so this puts a whole-note sensitive flag back in view where a [!sensitive] line would be.
    public string SensitivityNotice => IsSensitive
        ? "> [!sensitive] This entire note is private — never share it with anyone but the master user.\n\n"
        : "";

    public string Url => $"obsidian://open?vault={Uri.EscapeDataString(Brain.VaultName)}&file={Uri.EscapeDataString(Name)}";

    private string AbsolutePath => System.IO.Path.Combine(Brain.VaultRoot, Path);

    internal record ParsedThought(string Kind, string SpanText, string Comment, string Confidence, string Created);
    internal record Parsed(string Body, IReadOnlyList<string> AliasList, IReadOnlyList<string> KeywordList, DateTime? Created, string? Type, bool IsSensitive,
        DateTime? Updated = null, int Confirmed = 1, string? Happened = null);

    // When the note was last written. Recall leans a little towards fresh notes.
    public DateTime? UpdatedUtc => Parse(File.ReadAllText(AbsolutePath)).Updated;
    // How many separate days a sweep wrote to this note again: a fact said once is weaker than one that keeps coming up.
    public int Confirmed => Parse(File.ReadAllText(AbsolutePath)).Confirmed;
    // When the thing the note is about took place (not when it was learned), so "last month" can find it.
    public (DateOnly From, DateOnly To)? Happened => ParseHappened(Parse(File.ReadAllText(AbsolutePath)).Happened);

    /// <summary>When it happened, in words ("12 December 2026", "3–5 October 2026"), or null if undated.</summary>
    public string? HappenedText => Happened is not { } h ? null
        : h.From == h.To ? h.From.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture)
        : $"{h.From.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture)} to {h.To.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture)}";

    // "2026-03-14", "2026-03" (the whole month) or "2026-03-01..2026-03-14".
    public static (DateOnly From, DateOnly To)? ParseHappened(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string[] parts = value.Trim().Split("..", 2);
        (DateOnly, DateOnly)? One(string v)
        {
            if (DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d))
                return (d, d);
            if (DateOnly.TryParseExact(v + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly m))
                return (m, m.AddMonths(1).AddDays(-1));
            return null;
        }
        (DateOnly From, DateOnly To)? first = One(parts[0]);
        if (first is null)
            return null;
        if (parts.Length == 1)
            return first;
        (DateOnly From, DateOnly To)? last = One(parts[1]);
        return last is null || last.Value.To < first.Value.From ? first : (first.Value.From, last.Value.To);
    }

    internal Note(long id, string title, string path, IReadOnlyList<string> aliases, IReadOnlyList<string> keywords)
    {
        this.id = id;
        Title = title;
        Path = path;
        Aliases = aliases;
        Keywords = keywords;
    }

    public List<Note> GetLinks() => Database.LinksFrom(id);

    public List<Note> GetReferences() => Database.LinksTo(id);

    public bool HasChildren() => Directory.Exists(System.IO.Path.Combine(Brain.VaultRoot, Name))
        && Directory.EnumerateFiles(System.IO.Path.Combine(Brain.VaultRoot, Name), "*.md", SearchOption.AllDirectories).Any();

    public List<Note> GetChildren() => Database.ChildrenOf(Name);

    public void Save(string content, IReadOnlyList<string> aliases, IReadOnlyList<string>? keywords = null)
    {
        Write(Path, CarryThoughtsInto(Content, content), aliases, Parse(File.ReadAllText(AbsolutePath)).Created, keywords: keywords ?? Keywords);
        Brain.Index();
    }

    public void Delete()
    {
        if (HasChildren())
            throw new InvalidOperationException($"'{Title}' has child notes and cannot be deleted.");
        File.Delete(AbsolutePath);
        Brain.Index();
    }

    // The old title becomes an alias on the winner, so existing [[links]] keep resolving.
    public void MergeInto(Note winner)
    {
        if (HasChildren())
            throw new InvalidOperationException($"'{Title}' is a hub and cannot be merged away.");

        List<string> combined = new(winner.Aliases);
        foreach (string alias in Aliases.Append(Title))
        {
            bool known = combined.Contains(alias, StringComparer.OrdinalIgnoreCase) || string.Equals(alias, winner.Title, StringComparison.OrdinalIgnoreCase);
            if (!known)
                combined.Add(alias);
        }
        string loserTitle = Title;
        string content = CarryThoughtsInto(Content, winner.Content);
        File.Delete(AbsolutePath);
        Write(winner.Path, content, combined, null);
        // The alias already catches anything missed, but repointed links read correctly in Obsidian too.
        Brain.RepointReferences(loserTitle, winner.Title);
        Brain.Index();
    }

    public string ToPrompt()
    {
        StringBuilder prompt = new($"Path: {Name}");
        if (Aliases.Count > 0)
            prompt.Append($"\nAliases: {string.Join(", ", Aliases)}");
        if (Keywords.Count > 0)
            prompt.Append($"\nKeywords: {string.Join(", ", Keywords)}");
        prompt.Append($"\n\n{Content}");
        return prompt.ToString();
    }

    // Everything above the first ## heading: enough to pin who someone is without the whole note.
    public string ToHeader()
    {
        StringBuilder header = new();
        if (Aliases.Count > 0)
            header.AppendLine($"Aliases: {string.Join(", ", Aliases)}");
        if (Keywords.Count > 0)
            header.AppendLine($"Keywords: {string.Join(", ", Keywords)}");
        foreach (string line in Content.Split('\n'))
        {
            if (line.StartsWith("## "))
                break;
            header.AppendLine(line);
        }
        return $"Path: {Name}\n\n{header.ToString().TrimEnd()}";
    }

    // spanText must be verbatim from the note; if the note changed since, the thought is kept as an orphan to re-anchor later.
    public void AddThought(string spanText, string comment, string confidence, string kind)
    {
        ParsedThought thought = new(kind, spanText, comment, confidence, DateTime.UtcNow.ToString("yyyy-MM-dd"));
        string newBody = InsertThought(Content, thought);
        Write(Path, newBody, Aliases, Parse(File.ReadAllText(AbsolutePath)).Created);
        Brain.Index();
    }


    /// ##########################
    ///     Thoughts (margin notes)
    /// ##########################
    // A thought's anchor is the nearest line above it that isn't blank or part of a callout.
    internal static List<ParsedThought> ParseThoughts(string body)
    {
        List<ParsedThought> thoughts = new();
        string[] lines = body.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            Match header = thoughtHeader.Match(lines[i]);
            if (!header.Success)
                continue;

            string comment = header.Groups[1].Value.Trim();
            string confidence = "unknown";
            string created = string.Empty;
            string kind = "observation";
            if (i + 1 < lines.Length)
            {
                Match meta = thoughtMeta.Match(lines[i + 1]);
                if (meta.Success)
                {
                    confidence = meta.Groups[1].Value.Trim();
                    created = meta.Groups[2].Value.Trim();
                    kind = meta.Groups[3].Value.Trim();
                }
            }

            string spanText = string.Empty;
            for (int j = i - 1; j >= 0; j--)
            {
                string candidate = lines[j].Trim();
                if (candidate.Length == 0 || candidate.StartsWith('>'))
                    continue;

                Match marker = listMarker.Match(candidate);
                spanText = marker.Success ? marker.Groups[1].Value : candidate;
                break;
            }
            // A parked thought's line is the wrapper, not its fact. Unwrapped here, every edit used to wrap it once more
            // ("Was anchored to: "Was anchored to: "…""") because the wrapper itself became the anchor nobody could find.
            while (orphanWrapper.Match(spanText) is { Success: true } wrapped)
                spanText = wrapped.Groups[1].Value;

            thoughts.Add(new ParsedThought(kind, spanText, comment, confidence, created));
        }
        return thoughts;
    }

    // Taken out before a model edits the note so it never sees, and can't garble, the thoughts already there.
    internal static (string Body, List<ParsedThought> Removed) StripThoughts(string body)
    {
        List<ParsedThought> removed = ParseThoughts(body);
        if (removed.Count == 0)
            return (body, removed);


        string[] lines = body.Replace("\r\n", "\n").Split('\n');
        List<string> kept = new();
        for (int i = 0; i < lines.Length; i++)
        {
            if (thoughtHeader.IsMatch(lines[i]))
            {
                if (i + 1 < lines.Length && thoughtMeta.IsMatch(lines[i + 1]))
                    i++;
                continue;
            }
            kept.Add(lines[i]);
        }
        string stripped = $"{Regex.Replace(string.Join('\n', kept), @"\n{3,}", "\n\n").TrimEnd()}\n";
        return (stripped, removed);
    }

    // A thought whose anchor is gone goes to a "needs re-anchoring" section, so nothing is silently lost.
    internal static string InsertThought(string body, ParsedThought thought)
    {
        string callout = $"{CALLOUT_INDENT}> [!ari-thought] {thought.Comment}\n" +
                         $"{CALLOUT_INDENT}> confidence: {thought.Confidence} · {thought.Created} · kind: {thought.Kind}";

        int anchorIndex = string.IsNullOrEmpty(thought.SpanText) ? -1 : body.IndexOf(thought.SpanText, StringComparison.Ordinal);
        if (anchorIndex >= 0)
        {
            int lineEnd = body.IndexOf('\n', anchorIndex);
            if (lineEnd < 0)
                lineEnd = body.Length;
            return $"{body[..lineEnd]}\n{callout}{body[lineEnd..]}";
        }

        string orphanEntry = $"- Was anchored to: \"{thought.SpanText}\"\n{callout}";
        int headerIndex = body.IndexOf(ORPHAN_HEADER, StringComparison.Ordinal);
        if (headerIndex >= 0)
        {
            int sectionEnd = body.IndexOf("\n## ", headerIndex + ORPHAN_HEADER.Length, StringComparison.Ordinal);
            if (sectionEnd < 0)
                sectionEnd = body.Length;
            return $"{body[..sectionEnd].TrimEnd()}\n\n{orphanEntry}\n{body[sectionEnd..]}";
        }
        return $"{body.TrimEnd()}\n\n{ORPHAN_HEADER}\n\n{orphanEntry}\n";
    }

    // Any path that replaces a note's body wholesale goes through this, so no thought is lost to an edit.
    // dropped: thoughts the edit deliberately took out. Putting those back made a margin thought impossible to delete:
    // every save re-added it, and the memory keeper looped trying to remove the copies.
    internal static string CarryThoughtsInto(string oldBody, string newBody, IReadOnlySet<string>? dropped = null)
    {
        foreach (ParsedThought thought in ParseThoughts(oldBody))
        {
            if (dropped is not null && dropped.Contains(thought.Comment))
                continue;
            // The edit may already have kept it.
            if (!newBody.Contains(thought.Comment, StringComparison.Ordinal))
                newBody = InsertThought(newBody, thought);
        }
        return newBody;
    }

    // A thought's confidence line whose thought line was deleted is left over junk: it no longer belongs to anything.
    internal static string RemoveOrphanThoughtMeta(string body)
    {
        string[] lines = body.Replace("\r\n", "\n").Split('\n');
        List<string> kept = new();
        foreach (string line in lines)
        {
            if (thoughtMeta.IsMatch(line))
            {
                string? previous = kept.LastOrDefault(l => l.Trim().Length > 0);
                if (previous is null || !thoughtHeader.IsMatch(previous))
                    continue;
            }
            kept.Add(line);
        }
        return string.Join('\n', kept);
    }
    /// ##########################


    /// ##########################
    ///     File format
    /// ##########################
    internal static Parsed Parse(string raw)
    {
        string body = raw;
        List<string> aliases = new();
        List<string> keywords = new();
        DateTime? created = null;
        string? type = null;
        bool isSensitive = false;
        DateTime? updated = null;
        int confirmed = 1;
        string? happened = null;

        Match frontmatter = frontmatterBlock.Match(raw);
        // An unterminated fence would otherwise silently read as "no frontmatter" with no signal — warn instead.
        if (!frontmatter.Success && raw.StartsWith("---\n", StringComparison.Ordinal))
            Common.Shared.Logger.LogWarning(
                "[Note] Frontmatter fence looks unterminated — treating as no frontmatter. First {MaxLength} chars: {Snippet}",
                MAX_ERROR_SNIPPET_LENGTH,
                raw.Length > MAX_ERROR_SNIPPET_LENGTH ? raw[..MAX_ERROR_SNIPPET_LENGTH] : raw);
        if (frontmatter.Success)
        {
            body = raw[frontmatter.Length..];
            string head = frontmatter.Groups[1].Value;
            Match aliasMatch = aliasesLine.Match(head);
            if (aliasMatch.Success)
                foreach (Match value in quotedValue.Matches(aliasMatch.Groups[1].Value))
                    aliases.Add(value.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\"));
            Match keywordMatch = keywordsLine.Match(head);
            if (keywordMatch.Success)
                foreach (Match value in quotedValue.Matches(keywordMatch.Groups[1].Value))
                    keywords.Add(value.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\"));
            Match typeMatch = typeLine.Match(head);
            if (typeMatch.Success)
                type = typeMatch.Groups[1].Value.Trim();
            isSensitive = sensitiveLine.IsMatch(head);
            Match createdMatch = createdLine.Match(head);
            if (createdMatch.Success && DateTime.TryParse(createdMatch.Groups[1].Value, null, DateTimeStyles.AdjustToUniversal, out DateTime parsed))
                created = parsed;
            Match updatedMatch = updatedLine.Match(head);
            if (updatedMatch.Success && DateTime.TryParse(updatedMatch.Groups[1].Value, null, DateTimeStyles.AdjustToUniversal, out DateTime upd))
                updated = upd;
            Match confirmedMatch = confirmedLine.Match(head);
            if (confirmedMatch.Success && int.TryParse(confirmedMatch.Groups[1].Value, out int c) && c > 0)
                confirmed = c;
            Match happenedMatch = happenedLine.Match(head);
            if (happenedMatch.Success && ParseHappened(happenedMatch.Groups[1].Value) is not null)
                happened = happenedMatch.Groups[1].Value.Trim();
        }
        return new Parsed(body, aliases, keywords, created, type, isSensitive, updated, confirmed, happened);
    }

    // Written to a temp file and renamed, so a crash never leaves a half-written note. Unset type, created, keywords and
    // sensitivity keep the note's existing values, so a rewrite for another reason never strips them.
    internal static void Write(string relativePath, string body, IReadOnlyList<string> aliases, DateTime? created, string? type = null, IReadOnlyList<string>? keywords = null, bool? isSensitive = null,
        int? confirmed = null, string? happened = null)
    {
        string file = System.IO.Path.Combine(Brain.VaultRoot, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);

        if (File.Exists(file))
        {
            Parsed existing = Parse(File.ReadAllText(file));
            type ??= existing.Type;
            created ??= existing.Created;
            keywords ??= existing.KeywordList;
            isSensitive ??= existing.IsSensitive;
            confirmed ??= existing.Confirmed;
            happened ??= existing.Happened;
        }

        StringBuilder content = new();
        content.AppendLine("---");
        if (aliases.Count > 0)
            content.AppendLine($"aliases: [{QuotedList(aliases)}]");
        if (keywords is { Count: > 0 })
            content.AppendLine($"keywords: [{QuotedList(keywords)}]");
        if (!string.IsNullOrWhiteSpace(type))
            content.AppendLine($"type: {type.Trim()}");
        if (isSensitive == true)
            content.AppendLine("sensitive: true");
        content.AppendLine($"created: {(created ?? DateTime.UtcNow).ToString(TIMESTAMP_FORMAT)}");
        content.AppendLine($"updated: {DateTime.UtcNow.ToString(TIMESTAMP_FORMAT)}");
        if (confirmed is > 1)
            content.AppendLine($"confirmed: {confirmed}");
        if (!string.IsNullOrWhiteSpace(happened) && ParseHappened(happened) is not null)
            content.AppendLine($"happened: {happened.Trim()}");
        content.AppendLine("---");
        content.Append(body.TrimEnd());
        content.AppendLine();

        string temp = $"{file}.tmp";
        File.WriteAllText(temp, content.ToString());
        File.Move(temp, file, overwrite: true);
    }

    private static string QuotedList(IEnumerable<string> values) =>
        string.Join(", ", values.Select(value => $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\""));
    /// ##########################
}
