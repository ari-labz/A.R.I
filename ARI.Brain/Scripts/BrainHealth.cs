using System.Text.RegularExpressions;

namespace ARI.BrainVault;

// Only titles and counts: no note is changed and no note's text leaves the brain. UnresolvedLinks is -1 when the index
// hasn't changed since it was last read and the count isn't to hand.
public sealed record BrainHealthReport(
    int Notes,
    IReadOnlyList<string> DeadEnds,
    IReadOnlyList<string> Orphans,
    IReadOnlyList<string> Untyped,
    IReadOnlyList<string> Stale,
    IReadOnlyList<(string A, string B)> DuplicateCandidates,
    int UnresolvedLinks);

// It only reports: what to do about each finding is the owner's call, and Engram makes any fix later while Ari is idle.
public static class BrainHealth
{
    private const int SAMPLE_LIMIT = 60;
    private const int UNKNOWN_COUNT = -1;
    private static readonly TimeSpan staleAfter = TimeSpan.FromDays(120);

    public static BrainHealthReport Scan()
    {
        List<string> deadEnds = new();
        List<string> orphans = new();
        List<string> untyped = new();
        List<string> stale = new();
        Dictionary<string, List<string>> titlesByFingerprint = new(StringComparer.Ordinal);
        int total = 0;

        foreach (string title in Brain.GetTitles())
        {
            Note? note = Brain.GetNote(title);
            if (note is null)
                continue;

            total++;
            if (note.GetLinks().Count == 0)
                deadEnds.Add(note.Title);
            if (note.GetReferences().Count == 0)
                orphans.Add(note.Title);
            if (string.IsNullOrWhiteSpace(note.Type))
                untyped.Add(note.Title);

            string file = Path.Combine(Brain.VaultRoot, note.Path);
            if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > staleAfter)
                stale.Add(note.Title);

            string fingerprint = Fingerprint(note.Title);
            if (fingerprint.Length == 0)
                continue;
            if (!titlesByFingerprint.TryGetValue(fingerprint, out List<string>? sameTitles))
                titlesByFingerprint[fingerprint] = sameTitles = new();
            sameTitles.Add(note.Title);
        }

        List<(string, string)> duplicates = titlesByFingerprint.Values.Where(titles => titles.Count > 1)
            .SelectMany(titles => titles.Skip(1).Select(other => (titles[0], other))).Take(SAMPLE_LIMIT).ToList();
        return new BrainHealthReport(total, deadEnds.Take(SAMPLE_LIMIT).ToList(), orphans.Take(SAMPLE_LIMIT).ToList(),
            untyped.Take(SAMPLE_LIMIT).ToList(), stale.Take(SAMPLE_LIMIT).ToList(), duplicates,
            Brain.IndexIfChanged()?.UnresolvedLinks.Count ?? UNKNOWN_COUNT);
    }

    // Titles that differ only by case, punctuation, a leading article or word order are most likely one thing under two names.
    private static string Fingerprint(string title)
    {
        string text = Regex.Replace(title.ToLowerInvariant(), @"\([^)]*\)", " ");
        text = Regex.Replace(text, @"[^a-z0-9 ]", " ");
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word is not ("the" or "a" or "an"))
            .OrderBy(word => word, StringComparer.Ordinal)
            .ToArray();
        return string.Join(' ', words);
    }
}
