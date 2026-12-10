using System.Text.RegularExpressions;

namespace ARI.BrainVault;

// One thing under two names is the commonest way the brain splits, so names are compared in code rather than left to the model.
public static class BrainNames
{
    private static readonly Regex nonWord = new(@"[^a-z0-9]+", RegexOptions.Compiled);

    private static List<string> Words(string name) =>
        nonWord.Split(Bare(name).ToLowerInvariant()).Where(w => w.Length > 0).ToList();

    private static string Joined(string name) => string.Concat(Words(name));

    private static string Bare(string name) => name.Contains('/') ? name[(name.LastIndexOf('/') + 1)..] : name;

    private static bool IsLog(string path) => path.StartsWith("Conversations/", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the shorter name is the start of the longer one, word for word ("Mac Studio" → "Mac Studio M1 Ultra").</summary>
    public static bool StartsLonger(string shorter, string longer)
    {
        List<string> a = Words(shorter), b = Words(longer);
        if (a.Count == 0 || a.Count >= b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i])
                return false;
        // "Bill" alone is too common a start to trust; a one-word start must be a distinctive word.
        return a.Count > 1 || a[0].Length >= 5;
    }

    /// <summary>True when the two names are the same thing written differently: spacing, punctuation, a short tail, or a small typo.</summary>
    public static bool Close(string x, string y)
    {
        string a = Joined(x), b = Joined(y);
        if (a.Length < 3 || b.Length < 3)
            return false;
        if (a == b)
            return true;
        if (StartsLonger(x, y) || StartsLonger(y, x))
            return true;
        int longest = Math.Max(a.Length, b.Length);
        int allowed = longest >= 12 ? 2 : longest >= 6 ? 1 : 0;
        return allowed > 0 && Math.Abs(a.Length - b.Length) <= allowed && Distance(a, b) <= allowed;
    }

    /// <summary>Notes (by title) whose title or an alias is close to <paramref name="name"/>, excluding the day logs and an exact match.</summary>
    public static List<string> CloseTo(string name)
    {
        string bare = Bare(name);
        HashSet<string> hits = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> pathOf = Database.AllNotes().GroupBy(n => n.Title, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Path, StringComparer.OrdinalIgnoreCase);
        void Consider(string title, string candidate)
        {
            if (pathOf.TryGetValue(title, out string? path) && IsLog(path))
                return;
            if (string.Equals(candidate, bare, StringComparison.OrdinalIgnoreCase))
                return;
            if (Close(bare, candidate))
                hits.Add(title);
        }
        foreach (string title in Database.AllTitles())
            Consider(title, title);
        foreach ((string title, string alias) in Database.AliasPairs())
            Consider(title, alias);
        return hits.ToList();
    }

    /// <summary>The one existing note a short name is the start of, or null when there is none or more than one.</summary>
    public static string? LongerFormOf(string name)
    {
        List<string> found = Database.AllNotes()
            .Where(n => !IsLog(n.Path) && StartsLonger(name, n.Title))
            .Select(n => n.Title).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    private static int Distance(string a, string b)
    {
        int[] prev = Enumerable.Range(0, b.Length + 1).ToArray(), cur = new int[b.Length + 1];
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
