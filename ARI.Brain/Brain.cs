using System.Globalization;
using System.Text.RegularExpressions;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.BrainVault;

public record IndexStats(int Notes, int Edges, int Aliases, int Thoughts, IReadOnlyList<string> UnresolvedLinks, IReadOnlyList<string> SkippedAliases, IReadOnlyList<string> SkippedNotes);
public record SearchResult(Note Note, double Score, int TermsMatched);
public record RecallPath(Note From, Note To, IReadOnlyList<Note> Notes);
public record RecallResult(IReadOnlyList<SearchResult> Candidates, IReadOnlyList<RecallPath> Paths);
public record ThoughtRecord(string Kind, string SpanText, string Comment, string Confidence, string Created);

// A note is structured (frontmatter, aliases, thoughts, links), so it is only ever changed through here: a raw file write would destroy what it wasn't told about.
public static class Brain
{
    private const double PATH_BONUS = 60.0;

    private static readonly Regex wikiLink = new(@"\[\[([^\]|]+?)(?:\|[^\]]*)?\]\]", RegexOptions.Compiled);
    // Pictures kept in the brain, linked from notes as ![[Images/name.png]]. They are files, not notes, so links to them are never graph edges or dead links.
    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif"];
    public const string IMAGES_FOLDER = "Images";
    public static bool IsImageTarget(string target) => ImageExtensions.Any(e => target.Trim().EndsWith(e, StringComparison.OrdinalIgnoreCase));
    private static readonly Regex invalidFileChars = new(@"[/\\:""?*|<>]", RegexOptions.Compiled);

    public static bool Ready { get; private set; }
    public static string VaultRoot { get; private set; } = string.Empty;
    public static string VaultName { get; private set; } = string.Empty;

    public static IndexStats Initialize(BrainConfig config)
    {
        VaultRoot = config.VaultPath.Length > 0
            ? config.VaultPath
            : Paths.Brain;
        VaultName = Path.GetFileName(VaultRoot);
        Database.Path = Path.Combine(VaultRoot, ".ari", "index.db");
        // A relative path lives with the master user's data: the working directory was "/" in Docker and a wiped build folder in dev.
        BrainBackup.Folder = Path.IsPathRooted(config.BackupPath)
            ? config.BackupPath
            : Path.GetFullPath(Path.Combine(Paths.AppData, "Server", config.BackupPath));
        BrainBackup.MaxBackups = config.MaxBackups;
        Directory.CreateDirectory(VaultRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(Database.Path)!);
        IndexStats stats = Index();
        Ready = true;
        return stats;
    }

    private static readonly object indexLock = new();
    private static (int Count, DateTime Newest) lastIndexed;
    public static DateTime LastIndexedUtc { get; private set; }

    // When any note was last written; standing answers older than this are out of date.
    public static DateTime LatestNoteUpdateUtc() => Database.NoteFacts().Values.Select(f => f.Updated).DefaultIfEmpty(DateTime.MinValue).Max();

    // Safe at any time, since the index is disposable; an unreadable note is skipped rather than failing the rebuild.
    public static IndexStats Index()
    {
        lock (indexLock)
        {
            List<(string Path, Note.Parsed Parsed, DateTime Updated)> files = new();
            int count = 0;
            DateTime newest = DateTime.MinValue;
            foreach (string file in Directory.EnumerateFiles(VaultRoot, "*.md", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(VaultRoot, file).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.Split('/').Any(segment => segment.StartsWith('.')))
                    continue;
                try
                {
                    DateTime updated = File.GetLastWriteTimeUtc(file);
                    files.Add((relative, Note.Parse(File.ReadAllText(file)), updated));
                    count++;
                    if (updated > newest)
                        newest = updated;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Shared.Logger.LogWarning("[Brain] skipped unreadable note '{Note}' while indexing: {Error}", relative, ex.Message);
                }
            }
            IndexStats stats = Database.Rebuild(files);
            lastIndexed = (count, newest);
            LastIndexedUtc = DateTime.UtcNow;
            return stats;
        }
    }

    // File times and count only, no parsing: a changed count also catches deletions, which leave no newer file time behind.
    public static IndexStats? IndexIfChanged()
    {
        int count = 0;
        DateTime newest = DateTime.MinValue;
        foreach (string file in Directory.EnumerateFiles(VaultRoot, "*.md", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(VaultRoot, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Split('/').Any(segment => segment.StartsWith('.')))
                continue;
            count++;
            DateTime updated = File.GetLastWriteTimeUtc(file);
            if (updated > newest)
                newest = updated;
        }
        return (count, newest) == lastIndexed ? null : Index();
    }

    /// ##########################
    ///     Reads
    /// ##########################
    // Callers never have to get the on-disk .md detail right.
    public static Note? GetNote(string name) => Database.FindNote(StripMdExtension(name));

    internal static string StripMdExtension(string name) =>
        name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? name[..^3] : name;

    // Frontmatter and the title are built from their own fields, so a model-written copy of either would corrupt the file.
    public static string StripAccidentalFrontmatter(string content, string name)
    {
        string bareTitle = name.Contains('/') ? name[(name.LastIndexOf('/') + 1)..] : name;
        string text = content.TrimStart();

        if (text.StartsWith("---", StringComparison.Ordinal))
        {
            int close = text.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (close >= 0)
            {
                int afterFence = text.IndexOf('\n', close + 1);
                text = (afterFence >= 0 ? text[(afterFence + 1)..] : string.Empty).TrimStart();
            }
        }

        Match heading = Regex.Match(text, @"^#\s+(.+?)\s*\r?\n");
        if (heading.Success && string.Equals(heading.Groups[1].Value.Trim(), bareTitle, StringComparison.OrdinalIgnoreCase))
            text = text[heading.Length..].TrimStart();

        return text;
    }

    public static List<string> GetTitles() => Database.AllTitles();

    public static List<string> GetPaths() => Database.AllPaths();

    public static IEnumerable<Note> AllNotes() => Database.AllNotes();

    public static List<string> GetTitlesByFolder(string folderPath) => Database.TitlesInFolder(folderPath);

    public static Dictionary<string, List<string>> GetAliases()
    {
        Dictionary<string, List<string>> result = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string title, string alias) in Database.AliasPairs())
        {
            if (!result.TryGetValue(title, out List<string>? list))
                result[title] = list = new List<string>();
            list.Add(alias);
        }
        return result;
    }

    public static List<string> GetWikilinks(string markdown)
    {
        List<string> links = new();
        foreach (Match match in wikiLink.Matches(markdown))
        {
            string target = match.Groups[1].Value.Trim();
            if (IsImageTarget(target))
                continue;
            if (target.Length > 0 && !links.Contains(target, StringComparer.OrdinalIgnoreCase))
                links.Add(target);
        }
        return links;
    }

    // After a rename or merge, so links never keep pointing at a name that is now only an alias. The caller reindexes once.
    public static List<string> RepointReferences(string fromTitle, string toTitle)
    {
        List<string> changed = new();
        if (string.IsNullOrWhiteSpace(fromTitle) || string.IsNullOrWhiteSpace(toTitle))
            return changed;
        if (string.Equals(fromTitle, toTitle, StringComparison.OrdinalIgnoreCase))
            return changed;
        Regex pattern = new(@"\[\[" + Regex.Escape(fromTitle) + @"(\|[^\]]*)?\]\]", RegexOptions.IgnoreCase);
        foreach (string file in Directory.EnumerateFiles(VaultRoot, "*.md", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(VaultRoot, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Split('/').Any(segment => segment.StartsWith('.')))
                continue;
            string text = File.ReadAllText(file);
            string updated = pattern.Replace(text, match => $"[[{toTitle}{match.Groups[1].Value}]]");
            if (updated == text)
                continue;
            string temp = $"{file}.tmp";
            File.WriteAllText(temp, updated);
            File.Move(temp, file, overwrite: true);
            changed.Add(relative);
        }
        return changed;
    }

    // Aliases have already resolved by now, so a link that still finds nothing is dead and becomes plain text.
    public static int StripUnresolvedLinks()
    {
        HashSet<string> known = new(StringComparer.OrdinalIgnoreCase);
        foreach (string title in Database.AllTitles())
            known.Add(title);
        foreach ((string _, string alias) in Database.AliasPairs())
            known.Add(alias);
        foreach (string path in Database.AllPaths())
            known.Add(path);

        Regex link = new(@"\[\[([^\]|]+?)(\|[^\]]*)?\]\]", RegexOptions.Compiled);
        int changed = 0;
        foreach (string file in Directory.EnumerateFiles(VaultRoot, "*.md", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(VaultRoot, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Split('/').Any(segment => segment.StartsWith('.')))
                continue;
            string text = File.ReadAllText(file);
            string updated = link.Replace(text, match =>
            {
                string target = match.Groups[1].Value.Trim();
                if (known.Contains(target) || IsImageTarget(target))
                    return match.Value;
                return match.Groups[2].Success ? match.Groups[2].Value.TrimStart('|') : target;
            });
            if (updated == text)
                continue;
            string temp = $"{file}.tmp";
            File.WriteAllText(temp, updated);
            File.Move(temp, file, overwrite: true);
            changed++;
        }
        if (changed > 0)
            Index();
        return changed;
    }
    /// ##########################


    /// ##########################
    ///     Thoughts (margin annotations)
    /// ##########################
    // For moving text between notes: the caller puts each thought back beside its fact.
    public static (string Body, List<ThoughtRecord> Thoughts) TakeThoughts(string body)
    {
        (string stripped, List<Note.ParsedThought> removed) = Note.StripThoughts(body);
        stripped = Regex.Replace(stripped, @"(?m)^\s*- Was anchored to: "".*""\s*\n?", "");
        stripped = Regex.Replace(stripped, @"(?m)^## Ari's Thoughts \(needs re-anchoring\)\s*\n?", "");
        Regex orphan = new(@"^Was anchored to: ""(.*)""$");
        return (Regex.Replace(stripped, @"\n{3,}", "\n\n").Trim(),
                removed.Select(t => new ThoughtRecord(t.Kind, orphan.Match(t.SpanText) is { Success: true } m ? m.Groups[1].Value : t.SpanText, t.Comment, t.Confidence, t.Created)).ToList());
    }

    public static string PlaceThought(string body, ThoughtRecord t) => Note.InsertThought(body, new Note.ParsedThought(t.Kind, t.SpanText, t.Comment, t.Confidence, t.Created));

    // Thoughts are not carried over: only for code that has already placed them itself.
    public static void ReplaceBody(string name, string body)
    {
        if (GetNote(name) is not { } n)
            return;
        Note.Write(n.Path, StripSelfLinks(NormaliseLinks(body), n.Name), n.Aliases, null);
        Index();
    }

    public static void AddThought(string noteName, string spanText, string comment, string confidence, string kind) =>
        GetNote(noteName)?.AddThought(spanText, comment, confidence, kind);

    public static List<ThoughtRecord> GetThoughts(string noteName)
    {
        Note? note = GetNote(noteName);
        return note is null ? new List<ThoughtRecord>() : Database.ThoughtsForNote(note.id);
    }

    public static List<(string NoteTitle, ThoughtRecord Thought)> GetRecentThoughts(int limit = 20) => Database.RecentThoughts(limit);
    /// ##########################


    /// ##########################
    ///     Search
    /// ##########################
    public static List<SearchResult> Search(IReadOnlyList<string> terms, int resultLimit = 25) => Database.Search(terms, resultLimit);

    public static List<SearchResult> SearchNear(Note anchor, IReadOnlyList<string> terms, int maxJumps = 3, int resultLimit = 25) =>
        Database.SearchNear(anchor.id, terms, maxJumps, resultLimit);

    public static List<RecallPath> FindConnectingPaths(IReadOnlyList<Note> seeds, int maxJumps = 3) => FindConnectingPaths(seeds, maxJumps, Database.Links());

    // One walk per seed, meet-in-the-middle on the intersection.
    private static List<RecallPath> FindConnectingPaths(IReadOnlyList<Note> seeds, int maxJumps, Dictionary<long, List<long>> links)
    {
        if (seeds.Count < 2)
            return new List<RecallPath>();

        Dictionary<Note, Dictionary<long, (int Depth, long? Predecessor)>> reach = new();
        foreach (Note seed in seeds)
            reach[seed] = Database.Walk(links, seed.id, maxJumps);

        List<RecallPath> paths = new();
        for (int i = 0; i < seeds.Count; i++)
        {
            for (int j = i + 1; j < seeds.Count; j++)
            {
                long? meetingPoint = reach[seeds[i]].Keys.Intersect(reach[seeds[j]].Keys)
                    .OrderBy(id => reach[seeds[i]][id].Depth + reach[seeds[j]][id].Depth)
                    .Cast<long?>().FirstOrDefault();
                if (meetingPoint is null)
                    continue;

                List<Note> notes = WalkBack(reach[seeds[i]], meetingPoint.Value);
                notes.Reverse();
                notes.AddRange(WalkBack(reach[seeds[j]], meetingPoint.Value).Skip(1));
                paths.Add(new RecallPath(seeds[i], seeds[j], notes));
            }
        }
        return paths;
    }

    // Four searches, each good at a different miss, merged by rank so none drowns the others (reciprocal rank fusion):
    //   words    — the keyword search, with notes near the best hits and on paths between the terms;
    //   meaning  — the closest notes by embedding, found by the caller (it is async and may time out);
    //   links    — notes linked from the top hits of either, so a related note with none of the words still comes up;
    //   time     — when the message names a time, the day notes and events from then.
    // Then small nudges: fresher, more often confirmed and closer to the asked time rank a little higher (at most about ±25%).
    public static RecallResult Recall(IReadOnlyList<string> terms, int hopLimit = 3, int seedNearLimit = 25, int topLimit = 25,
        IReadOnlyList<(Note Note, double Similarity)>? meaning = null, TimeWindow? window = null, DateTime? nowUtc = null)
    {
        meaning ??= [];
        if (terms.Count == 0 && meaning.Count == 0 && window is null)
            return new RecallResult(new List<SearchResult>(), new List<RecallPath>());
        DateTime now = nowUtc ?? DateTime.UtcNow;
        Dictionary<long, List<long>> links = Database.Links();

        (List<SearchResult> words, List<RecallPath> paths) = terms.Count > 0 ? WordSearch(terms, hopLimit, seedNearLimit, links) : (new(), new());
        List<Note> byMeaning = meaning.Select(m => m.Note).DistinctBy(n => n.id).ToList();
        Dictionary<long, Database.Facts> facts = Database.NoteFacts();
        List<Note> byLinks = LinkedTo(words.Take(LINK_SEEDS).Select(w => w.Note).Concat(byMeaning.Take(LINK_SEEDS)), links);
        List<Note> byTime = window is { } w0 ? FromThen(w0, facts) : new();

        Dictionary<long, double> fused = new();
        Dictionary<long, Note> notes = new();
        void Add(IEnumerable<Note> ranked)
        {
            int rank = 0;
            foreach (Note n in ranked.Take(FUSION_DEPTH))
            {
                rank++;
                fused[n.id] = fused.GetValueOrDefault(n.id) + 1.0 / (RRF_K + rank);
                notes.TryAdd(n.id, n);
            }
        }
        Add(words.Select(r => r.Note));
        Add(byMeaning);
        Add(byLinks);
        Add(byTime);

        Dictionary<long, int> termsMatched = words.ToDictionary(r => r.Note.id, r => r.TermsMatched);
        List<SearchResult> ranked = fused
            .Select(kv => new SearchResult(notes[kv.Key], kv.Value * Nudge(notes[kv.Key], facts.GetValueOrDefault(kv.Key), now, window), termsMatched.GetValueOrDefault(kv.Key)))
            .OrderByDescending(r => r.Score).ThenByDescending(r => r.TermsMatched)
            .Take(topLimit)
            .ToList();
        return new RecallResult(ranked, paths);
    }

    private const int RRF_K = 60;
    private const int FUSION_DEPTH = 50;
    private const int LINK_SEEDS = 5;

    // The old keyword recall, now one voice of four: direct hits, hits near them, a bonus for lying on a path between terms.
    private static (List<SearchResult> Words, List<RecallPath> Paths) WordSearch(IReadOnlyList<string> terms, int hopLimit, int seedNearLimit, Dictionary<long, List<long>> links)
    {
        // A note scores the same wherever the search starts, so it is searched for once and each starting point only filters.
        List<SearchResult> everyHit = Search(terms, int.MaxValue);
        List<SearchResult> directResults = everyHit.Take(seedNearLimit).ToList();

        List<SearchResult> indirectResults = new();
        foreach (SearchResult seed in directResults)
        {
            Dictionary<long, (int Depth, long? Predecessor)> near = Database.Walk(links, seed.Note.id, hopLimit);
            indirectResults.AddRange(everyHit.Where(hit => near.ContainsKey(hit.Note.id)).Take(seedNearLimit));
        }

        List<SearchResult> allResults = Dedup(directResults.Concat(indirectResults));
        (List<SearchResult> boosted, List<RecallPath> paths) = Pathfind(terms, hopLimit, allResults, links);
        return (boosted.OrderByDescending(c => c.Score).ThenByDescending(c => c.TermsMatched).ToList(), paths);
    }

    // Linked from the most seeds first; a hub linked to everything counts for less (1/sqrt of its link count).
    private static List<Note> LinkedTo(IEnumerable<Note> seeds, Dictionary<long, List<long>> links)
    {
        HashSet<long> seedIds = seeds.Select(n => n.id).ToHashSet();
        Dictionary<long, double> score = new();
        foreach (long seed in seedIds)
            foreach (long next in links.GetValueOrDefault(seed) ?? [])
                if (!seedIds.Contains(next))
                    score[next] = score.GetValueOrDefault(next) + 1.0 / Math.Sqrt(Math.Max(1, links.GetValueOrDefault(next)?.Count ?? 1));
        return score.OrderByDescending(kv => kv.Value).Take(FUSION_DEPTH).Select(kv => Database.NoteById(kv.Key)).ToList();
    }

    // Day notes inside the window and notes whose subject happened in it, closest first.
    private static List<Note> FromThen(TimeWindow window, Dictionary<long, Database.Facts> facts)
    {
        List<(long Id, double Closeness)> hits = new();
        foreach ((long id, Database.Facts f) in facts)
        {
            if (f.From is { } from && f.To is { } to && window.Closeness(from, to) > 0)
                hits.Add((id, window.Closeness(from, to)));
        }
        for (DateOnly d = window.From; d <= window.To && d.DayNumber - window.From.DayNumber < 62; d = d.AddDays(1))
            if (GetNote(DailyNoteName(d.ToDateTime(TimeOnly.MinValue))) is { } day)
                hits.Add((day.id, 1));
        return hits.OrderByDescending(h => h.Closeness).Select(h => h.Id).Distinct().Take(FUSION_DEPTH).Select(Database.NoteById).ToList();
    }

    private static readonly Regex dailyTitle = new(@"^(\d{1,2})(?:st|nd|rd|th) ([A-Za-z]+) (\d{4})$", RegexOptions.Compiled);

    // The same nudges as the paper this follows: recency ±10%, time asked about ±10%, confirmations ±5%.
    internal static double Nudge(Note note, Database.Facts f, DateTime now, TimeWindow? window)
    {
        double recency = f.Updated == DateTime.MinValue ? 0.5 : Math.Clamp(1 - (now - f.Updated).TotalDays / 365.0, 0.1, 1.0);
        double proof = Math.Clamp(0.5 + Math.Log(Math.Max(1, f.Confirmed)) / 10.0, 0, 1);
        double nudge = (1 + 0.2 * (recency - 0.5)) * (1 + 0.1 * (proof - 0.5));
        if (window is { } w)
        {
            double when = 0.5;
            if (f.From is { } from && f.To is { } to)
                when = w.Closeness(from, to);
            else if (dailyTitle.Match(note.Title) is { Success: true } m
                && DateOnly.TryParseExact($"{m.Groups[1].Value} {m.Groups[2].Value} {m.Groups[3].Value}", "d MMMM yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
                when = w.Closeness(day, day);
            nudge *= 1 + 0.2 * (when - 0.5);
        }
        return nudge;
    }

    // A note found by several searches counts once, at its best score.
    private static List<SearchResult> Dedup(IEnumerable<SearchResult> results)
    {
        Dictionary<long, SearchResult> best = new();
        foreach (SearchResult candidate in results)
            if (!best.TryGetValue(candidate.Note.id, out SearchResult? existing) || candidate.Score > existing.Score)
                best[candidate.Note.id] = candidate;
        return best.Values.ToList();
    }

    // One anchor per term, not per result: cross-linking every match is mostly noise on a dense graph.
    private static (List<SearchResult> Boosted, List<RecallPath> Paths) Pathfind(IReadOnlyList<string> terms, int hopLimit, List<SearchResult> results, Dictionary<long, List<long>> links)
    {
        List<Note> anchors = terms
            .Select(term => Search(new List<string> { term }, 1).FirstOrDefault()?.Note)
            .Where(note => note is not null)
            .Select(note => note!)
            .DistinctBy(note => note.id)
            .ToList();

        List<RecallPath> paths = FindConnectingPaths(anchors, hopLimit, links);
        HashSet<long> onPath = paths.SelectMany(path => path.Notes).Select(note => note.id).ToHashSet();

        List<SearchResult> boosted = results
            .Select(result => onPath.Contains(result.Note.id) ? result with { Score = result.Score + PATH_BONUS } : result)
            .ToList();

        return (boosted, paths);
    }

    private static List<Note> WalkBack(Dictionary<long, (int Depth, long? Predecessor)> reach, long from)
    {
        List<long> ids = new();
        long? current = from;
        while (current is not null)
        {
            ids.Add(current.Value);
            current = reach[current.Value].Predecessor;
        }
        return ids.Select(Database.NoteById).ToList();
    }
    /// ##########################


    /// ##########################
    ///     Writes (file first, then reindex)
    /// ##########################
    // The only way a new note should ever be created.
    public static Note AddNote(string name, string content, IReadOnlyList<string> aliases, string? type = null, IReadOnlyList<string>? keywords = null, bool? isSensitive = null)
    {
        name = StripMdExtension(name);
        // A project, person or place named without a folder goes in its own.
        if (!name.Contains('/') && FolderForType(type) is { } folder)
            name = $"{folder}/{name}";
        WriteNamed(name, content, aliases, type, keywords, isSensitive);
        Index();
        return GetNote(name)!;
    }

    // A malformed newName is an in-place edit, not a rename, so bad model output can't rename a note.
    public static Note EditNote(string name, string content, IReadOnlyList<string> aliases, string? newName = null, string? type = null, IReadOnlyList<string>? keywords = null, bool? isSensitive = null, ICollection<string>? repointedPaths = null, IReadOnlySet<string>? droppedThoughts = null)
    {
        name = StripMdExtension(name);
        if (newName is not null)
            newName = StripMdExtension(newName);
        string newBareTitle = newName is null ? string.Empty
            : (newName.Contains('/') ? newName[(newName.LastIndexOf('/') + 1)..] : newName).Trim();
        string oldBareTitle = name.Contains('/') ? name[(name.LastIndexOf('/') + 1)..] : name;
        bool isRename = newBareTitle.Length > 0 && !string.Equals(newBareTitle, oldBareTitle, StringComparison.OrdinalIgnoreCase);

        if (!isRename)
        {
            WriteNamed(name, content, aliases, type, keywords, isSensitive, droppedThoughts);
            Index();
            return GetNote(name)!;
        }

        Note? old = GetNote(name);
        List<string> mergedAliases = new(aliases);
        string newContent = content;
        string? renamedFrom = null;
        string? mergedType = type;
        IReadOnlyList<string>? mergedKeywords = keywords is { Count: > 0 } ? keywords : null;
        bool? mergedIsSensitive = isSensitive;
        int? carriedConfirmed = null;
        string? carriedHappened = null;
        if (old is not null)
        {
            Note.Parsed oldMeta = Note.Parse(File.ReadAllText(Path.Combine(VaultRoot, old.Path)));
            (carriedConfirmed, carriedHappened) = (oldMeta.Confirmed, oldMeta.Happened);
            if (!mergedAliases.Contains(old.Title, StringComparer.OrdinalIgnoreCase))
                mergedAliases.Add(old.Title);
            newContent = Note.CarryThoughtsInto(old.Content, newContent);
            // Same fallback as WriteNamed — a rename shouldn't blank metadata the caller didn't restate.
            mergedType       ??= old.Type;
            mergedKeywords   = mergedKeywords is { Count: > 0 } ? mergedKeywords : old.Keywords;
            mergedIsSensitive ??= old.IsSensitive;
            File.Delete(Path.Combine(VaultRoot, old.Path));
            renamedFrom = old.Title;
        }
        Note.Write(PathFor(newName!), newContent, mergedAliases, null, mergedType, mergedKeywords, mergedIsSensitive, carriedConfirmed, carriedHappened);
        // The alias would still resolve them, but repointed links read correctly in Obsidian too.
        if (renamedFrom is not null)
        {
            List<string> repointed = RepointReferences(renamedFrom, newBareTitle);
            if (repointedPaths is not null) foreach (string path in repointed)
                repointedPaths.Add(path);
        }
        Index();
        return GetNote(newName!)!;
    }

    // Avoids retyping the whole note, and the risk of dropping part of it.
    public static Note PatchNote(string name, string oldString, string newString, IReadOnlyList<string>? aliases = null, string? newName = null, string? type = null, IReadOnlyList<string>? keywords = null, bool? isSensitive = null, ICollection<string>? repointedPaths = null)
    {
        name = StripMdExtension(name);
        Note? note = GetNote(name) ?? throw new InvalidOperationException($"No note named '{name}' found.");
        string body = note.Content;
        int firstIndex = body.IndexOf(oldString, StringComparison.Ordinal);
        if (firstIndex < 0)
            throw new InvalidOperationException(
                $"'{oldString}' was not found in '{name}' — it must match the note's current text exactly, including whitespace. " +
                "Re-check the note's content (search_brain/recall_memory) and try again with the exact text.");
        int secondIndex = body.IndexOf(oldString, firstIndex + oldString.Length, StringComparison.Ordinal);
        if (secondIndex >= 0)
            throw new InvalidOperationException(
                $"'{oldString}' matches more than once in '{name}' — include more surrounding text so the edit is unambiguous.");

        string patched = string.Concat(body.AsSpan(0, firstIndex), NormaliseLinks(newString), body.AsSpan(firstIndex + oldString.Length));
        // A thought inside the replaced text and absent from the new text was removed on purpose.
        HashSet<string> dropped = Note.ParseThoughts(oldString).Select(t => t.Comment)
            .Where(c => c.Length > 0 && !newString.Contains(c, StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        patched = Note.RemoveOrphanThoughtMeta(patched);
        return EditNote(name, patched, aliases ?? note.Aliases, newName, type, keywords, isSensitive, repointedPaths, dropped);
    }

    // After a sweep writes to a note: one more confirmation if it was last written on another day (several edits in one
    // sitting are one telling, not several), and when its subject happened if the sweep knows. Returns false for a bad date.
    public static bool Stamp(string name, DateTime? lastWrittenBefore, string? happened)
    {
        Note? note = GetNote(StripMdExtension(name));
        if (note is null)
            return false;
        bool badDate = !string.IsNullOrWhiteSpace(happened) && Note.ParseHappened(happened) is null;
        Note.Parsed meta = Note.Parse(File.ReadAllText(Path.Combine(VaultRoot, note.Path)));
        bool again = lastWrittenBefore is { } before && before.Date != DateTime.UtcNow.Date;
        if (!again && (badDate || string.IsNullOrWhiteSpace(happened)))
            return !badDate;
        Note.Write(note.Path, meta.Body, meta.AliasList, null, confirmed: again ? meta.Confirmed + 1 : null, happened: badDate ? null : happened);
        Index();
        return !badDate;
    }

    public static bool MergeNotes(string fromName, string intoName)
    {
        Note? from = GetNote(fromName);
        Note? into = GetNote(intoName);
        if (from is null || into is null || from.id == into.id)
            return false;
        from.MergeInto(into);
        return true;
    }

    public static void DeleteNote(string name) => GetNote(name)?.Delete();

    // Only these kinds own a folder outright; anything else stays where it was put.
    public static string? FolderForType(string? type) => type?.ToLowerInvariant() switch
    {
        "project" => "Projects", "person" => "People", "place" => "Places",
        _ => null,
    };

    /// <summary>Moves a note whose type owns a folder into it. Links are by title, so nothing else changes. Returns true if it moved.</summary>
    public static bool FileByType(string name)
    {
        Note? note = GetNote(name);
        if (note is null || FolderForType(note.Type) is not { } folder)
            return false;
        string top = note.Path.Contains('/') ? note.Path[..note.Path.IndexOf('/')] : "";
        // A note already filed under its folder (or a facet inside a person's folder) is left alone.
        if (top.Equals(folder, StringComparison.OrdinalIgnoreCase))
            return false;
        string target = Path.Combine(VaultRoot, folder, Path.GetFileName(note.Path));
        if (File.Exists(target))
            return false;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(Path.Combine(VaultRoot, note.Path), target);
        Index();
        return true;
    }

    public static int PurgeAllNotes()
    {
        int count = 0;
        foreach (string file in Directory.EnumerateFiles(VaultRoot, "*.md", SearchOption.AllDirectories))
        {
            if (Path.GetRelativePath(VaultRoot, file).Split(Path.DirectorySeparatorChar).Any(segment => segment.StartsWith('.')))
                continue;
            File.Delete(file);
            count++;
        }
        Index();
        return count;
    }
    /// ##########################


    /// ##########################
    ///     Dirty set (Refactor's work queue; lives in the index only)
    /// ##########################
    public static void MarkDirty(IEnumerable<string> titles) => Database.MarkDirty(titles);

    public static List<string> GetDirtyNotes() => Database.DirtyTitles();

    public static void ClearDirty(IEnumerable<string> titles) => Database.ClearDirty(titles);
    /// ##########################


    /// ##########################
    ///     Graph walk
    /// ##########################
    // Sprawl concentrates in the most-connected notes, so a walk starts there.
    public static List<Note> TopDegreeSeeds(int limit) => Database.SeedsByDegree(limit);

    // Refactor re-sorts by least recently refactored and keeps this as the tiebreak, so the whole vault rotates through.
    public static List<Note> AllSeedsByDegree() => Database.SeedsByDegree(int.MaxValue);

    // Null if the seed is unknown.
    public static string? Skeleton(string seedTitle, int depth = 6, int cap = 1000)
    {
        Note? seed = GetNote(seedTitle);
        return seed is null ? null : Database.Skeleton(seed.id, depth, cap);
    }
    /// ##########################


    /// ##########################
    ///     Internal
    /// ##########################
    // A note never links to itself: its subject is understood from its title.
    public static string StripSelfLinks(string content, string name)
    {
        string path = StripMdExtension(name).Trim();
        string title = path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path;
        return Regex.Replace(content, @"\[\[([^\]|]+?)(?:\|([^\]]*))?\]\]", m =>
        {
            string target = m.Groups[1].Value.Trim();
            if (!target.Equals(path, StringComparison.OrdinalIgnoreCase) && !target.Equals(title, StringComparison.OrdinalIgnoreCase))
                return m.Value;
            return m.Groups[2].Success && m.Groups[2].Value.Length > 0 ? m.Groups[2].Value : target;
        });
    }

    private static readonly Regex markdownLink = new(@"\[([^\]]+)\]\((?!https?:|mailto:|#)([^)]+)\)", RegexOptions.Compiled);

    // A model that mixes link styles can't leave links the graph can't follow.
    // A wikilink names a note by its title; a subject-folder prefix ([[Topics/X]]) is the path the writer was given,
    // not the title, so it is stripped. Titles are unique across folders, so nothing becomes ambiguous.
    private static readonly Regex folderWikiLink = new(@"\[\[(?:People|Places|Events|Relationships|Topics|Projects|Organisations|Groups)/([^\]|#]+)((?:[|#][^\]]*)?)\]\]", RegexOptions.Compiled);

    public static string NormaliseLinks(string content) => folderWikiLink.Replace(markdownLink.Replace(content, m =>
    {
        string target = Uri.UnescapeDataString(m.Groups[2].Value).Trim();
        if (target.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            target = target[..^3];
        string text = m.Groups[1].Value.Trim();
        return text.Equals(target, StringComparison.OrdinalIgnoreCase) ? $"[[{target}]]" : $"[[{target}|{text}]]";
    }), m => $"[[{m.Groups[1].Value.Split('/').Last()}{m.Groups[2].Value}]]");

    private static void WriteNamed(string name, string content, IReadOnlyList<string> aliases, string? type = null, IReadOnlyList<string>? keywords = null, bool? isSensitive = null, IReadOnlySet<string>? droppedThoughts = null)
    {
        content = StripSelfLinks(NormaliseLinks(content), name);
        Note? existing = GetNote(name);
        if (existing is not null)
        {
            // A content-only edit must never wipe metadata it wasn't told to change.
            string?                 mergedType       = type ?? existing.Type;
            IReadOnlyList<string>   mergedKeywords    = keywords is { Count: > 0 } ? keywords : existing.Keywords;
            bool?                   mergedIsSensitive = isSensitive ?? existing.IsSensitive;
            Note.Write(existing.Path, Note.CarryThoughtsInto(existing.Content, content, droppedThoughts), MergedAliases(existing, aliases), null, mergedType, mergedKeywords, mergedIsSensitive);
        }
        else
        {
            string targetPath = PathFor(name);
            string targetTitle = Path.GetFileNameWithoutExtension(targetPath);
            Note? titleClash = GetNote(targetTitle);
            if (titleClash is not null)
                throw new InvalidOperationException(
                    $"Can't create '{name}' — its title '{targetTitle}' is already used by a different note at '{titleClash.Path}'. " +
                    "Note titles must be unique vault-wide regardless of folder; pick a distinct title.");
            Note.Write(targetPath, content, aliases, null, type, keywords, isSensitive);
        }
    }

    private static List<string> MergedAliases(Note note, IReadOnlyList<string> incoming)
    {
        List<string> merged = new(note.Aliases);
        foreach (string alias in incoming)
            if (!merged.Contains(alias, StringComparer.OrdinalIgnoreCase) &&
                !string.Equals(alias, note.Title, StringComparison.OrdinalIgnoreCase))
                merged.Add(alias);
        return merged;
    }

    // e.g. Conversations/2026/10 - October/8th October 2026; the year and month hubs above it are its parents.
    public static string DailyNoteName(DateTime day)
    {
        int dayOfMonth = day.Day;
        string suffix = dayOfMonth is >= 11 and <= 13 ? "th" : (dayOfMonth % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
        string month = day.ToString("MMMM", CultureInfo.InvariantCulture);
        return $"Conversations/{day.Year}/{day:MM} - {month}/{dayOfMonth}{suffix} {month} {day.Year}";
    }

    private static readonly Regex bareDate = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);

    public static string PathFor(string noteName)
    {
        const int MAX_SEGMENT_LENGTH = 120;
        // A bare date is always a daily log, whether or not the model added the folder.
        if (bareDate.IsMatch(noteName.Trim()) && DateTime.TryParseExact(noteName.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day))
            noteName = DailyNoteName(day);
        IEnumerable<string> segments = noteName.Split('/')
            .Select(segment => invalidFileChars.Replace(segment, "").Trim())
            .Where(segment => segment.Length > 0)
            .Select(segment => segment.Length > MAX_SEGMENT_LENGTH ? segment[..MAX_SEGMENT_LENGTH] : segment);
        return string.Join('/', segments) + ".md";
    }
    /// ##########################
}
