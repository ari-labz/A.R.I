using System.Collections.Concurrent;
using ARI.BrainVault;

namespace ARI.LLM;

internal static class MoodAnchors
{
    private static readonly TimeSpan fade = TimeSpan.FromMinutes(45);
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DateTime>> lit = new();

    private static string Conversation(string key) => key.EndsWith(":memory", StringComparison.Ordinal) ? key[..^":memory".Length] : key;

    internal static IEnumerable<string> Of(Note note) => note.Keywords.Where(k => k.StartsWith('#') && k.Length > 1).Select(k => k.ToLowerInvariant());

    internal static void Light(string threadKey, Note note)
    {
        ConcurrentDictionary<string, DateTime> moods = lit.GetOrAdd(Conversation(threadKey), _ => new());
        foreach (string a in Of(note))
            moods[a] = DateTime.UtcNow;
    }

    internal static HashSet<string> Lit(string threadKey) =>
        lit.TryGetValue(Conversation(threadKey), out ConcurrentDictionary<string, DateTime>? moods)
            ? moods.Where(m => DateTime.UtcNow - m.Value < fade).Select(m => m.Key).ToHashSet()
            : new();

    internal static List<SearchResult> Rank(string threadKey, List<SearchResult> hits)
    {
        HashSet<string> now = Lit(threadKey);
        return hits.Select((h, i) => (h, i, anchors: Of(h.Note).ToList()))
            .OrderBy(x => x.anchors.Count == 0 ? 1 : x.anchors.Any(now.Contains) ? 0 : 2)
            .ThenBy(x => x.i)
            .Select(x => x.h).ToList();
    }
}
