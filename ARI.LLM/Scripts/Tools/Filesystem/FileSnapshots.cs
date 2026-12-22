namespace ARI.LLM;

internal sealed class FileSnapshots
{
    private readonly Dictionary<string, string> snapshots = new(StringComparer.OrdinalIgnoreCase);

    internal EditHistory? History { get; init; }

    // Keeps context lean: the model sees the outline first.
    private readonly HashSet<string> previewed = new(StringComparer.OrdinalIgnoreCase);
    // Lines one read_file may return. Coding raises it, since a small window costs a whole model turn per slice.
    internal int ReadWindow { get; set; } = Read.WINDOW_LINES;

    internal void MarkPreviewed(string absPath) => previewed.Add(absPath);
    internal bool WasPreviewed(string absPath) => previewed.Contains(absPath);

    // Re-reading a range already in context re-injects uncached tokens.
    private readonly Dictionary<string, List<(int Start, int End)>> readRanges = new(StringComparer.OrdinalIgnoreCase);

    internal string? RedundantRead(string absPath, int reqStart, int reqEnd)
        => readRanges.TryGetValue(absPath, out List<(int, int)>? r) ? RedundancyNudge(absPath, r, reqStart, reqEnd) : null;

    internal void RecordRead(string absPath, int start, int end)
    {
        if (!readRanges.TryGetValue(absPath, out List<(int, int)>? r))
            readRanges[absPath] = r = new();
        r.Add((start, end));
    }

    // Line numbers shifted, so recorded ranges are stale.
    internal void InvalidateReads(string absPath) => readRanges.Remove(absPath);

    // Shared by the server-disk and client-disk paths.
    internal static string? RedundancyNudge(string path, IReadOnlyList<(int Start, int End)> prior, int reqStart, int reqEnd)
    {
        foreach ((int s, int e) in prior)
            if (s <= reqStart && e >= reqEnd)
            {
                string seen = e == int.MaxValue ? $"from line {s} to the end" : $"lines {s}-{e}";
                return $"[Already read] You already read {seen} of '{path}' this session — scroll up to that result rather than re-reading it. Read a genuinely different range only if you must; otherwise you have this file, move on.";
            }

        if (reqEnd != int.MaxValue && reqEnd >= reqStart)
        {
            int reqLen = reqEnd - reqStart + 1;
            foreach ((int s, int e) in prior)
            {
                if (e == int.MaxValue)
                    continue;
                int overlap = Math.Min(e, reqEnd) - Math.Max(s, reqStart) + 1;
                if (overlap > 0 && overlap >= 0.6 * reqLen)
                    return $"[Already read] Lines {reqStart}-{reqEnd} of '{path}' mostly overlap lines {s}-{e} you already read this session — scroll up rather than re-reading a nudged window. You have enough of this file; move on and plan.";
            }
        }
        return null;
    }

    private readonly HashSet<string> readLedger = new(StringComparer.OrdinalIgnoreCase);
    internal void MarkRead(string path) => readLedger.Add(LedgerKey(path));
    internal bool WasRead(string path) => readLedger.Contains(LedgerKey(path));

    private static string LedgerKey(string path)
    {
        string key = path.Trim('"', '\'', ' ').Replace('\\', '/');
        while (key.StartsWith("./", StringComparison.Ordinal))
            key = key[2..];
        return key;
    }

    // Always overwrites, so revert goes back one edit.
    internal void TakeSnapshot(string absPath, string content)
        => snapshots[absPath] = content;

    internal bool TryRestore(string absPath, out string content)
        => snapshots.TryGetValue(absPath, out content!);
}
