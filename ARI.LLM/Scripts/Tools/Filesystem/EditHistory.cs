using System.Text.Json;

namespace ARI.LLM;

/// <summary>Undo for Ari's file changes. Before any file tool writes, deletes or moves a file, the old version is copied here, grouped by
/// reply, so a whole reply's changes can be put back (revert_edits, or the API). Kept on disk under EditHistory/&lt;thread&gt; so it
/// survives a restart; works in folders that aren't git repos. Only the first change to a file in a reply is saved: that is the state
/// before the reply.</summary>
internal sealed class EditHistory
{
    private readonly string dir;
    private readonly object gate = new();
    private int turn;
    private readonly HashSet<string> savedThisTurn = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Entry(int Turn, string Path, string? Backup, DateTime At);

    internal EditHistory(string dir)
    {
        this.dir = dir;
        turn = Load().Select(e => e.Turn).DefaultIfEmpty(0).Max();
    }

    private string Manifest => Path.Combine(dir, "manifest.jsonl");

    /// <summary>Called when a reply starts: changes from here on group under a new number.</summary>
    internal void BeginTurn() { lock (gate) { turn++; savedThisTurn.Clear(); } }

    /// <summary>Saves the file as it is now, before a tool changes it. A file that doesn't exist yet is recorded as absent, so undo deletes it.</summary>
    internal void Before(string absPath)
    {
        lock (gate)
        {
            if (!savedThisTurn.Add(absPath))
                return;
            try
            {
                Directory.CreateDirectory(dir);
                string? backup = null;
                if (File.Exists(absPath))
                {
                    backup = Path.Combine(dir, $"{turn}-{Guid.NewGuid():N}{Path.GetExtension(absPath)}");
                    File.Copy(absPath, backup);
                }
                File.AppendAllText(Manifest, JsonSerializer.Serialize(new Entry(turn, absPath, backup, DateTime.UtcNow)) + "\n");
            }
            catch { /* undo is a safety net; never block the edit itself */ }
        }
    }

    private List<Entry> Load()
    {
        List<Entry> list = new();
        if (!File.Exists(Manifest))
            return list;
        foreach (string line in File.ReadAllLines(Manifest))
            try { if (JsonSerializer.Deserialize<Entry>(line) is { } e) list.Add(e); } catch { }
        return list;
    }

    /// <summary>Puts back every file changed in the most recent reply that changed files (or in <paramref name="turns"/> replies, newest first).
    /// Returns a plain summary.</summary>
    internal string RevertLast(int turns = 1, bool excludeCurrent = true)
    {
        lock (gate)
        {
            List<Entry> all = Load();
            List<int> recent = all.Select(e => e.Turn).Where(t => !excludeCurrent || t != turn).Distinct().OrderByDescending(t => t).Take(Math.Max(1, turns)).ToList();
            if (recent.Count == 0)
                return "There are no file changes to undo in this conversation.";
            List<string> restored = new(), removed = new(), failed = new();
            foreach (Entry e in all.Where(e => recent.Contains(e.Turn)).OrderByDescending(e => e.Turn).ThenByDescending(e => e.At))
            {
                try
                {
                    if (e.Backup is null)
                    {
                        if (File.Exists(e.Path)) File.Delete(e.Path);
                        removed.Add(e.Path);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(e.Path)!);
                        File.Copy(e.Backup, e.Path, overwrite: true);
                        restored.Add(e.Path);
                    }
                }
                catch (Exception ex) { failed.Add($"{e.Path} ({ex.Message})"); }
            }
            foreach (Entry e in all.Where(e => recent.Contains(e.Turn) && e.Backup is not null))
                try { File.Delete(e.Backup!); } catch { }
            File.WriteAllLines(Manifest, all.Where(e => !recent.Contains(e.Turn)).Select(e => JsonSerializer.Serialize(e)));
            savedThisTurn.Clear();

            List<string> parts = new();
            if (restored.Count > 0) parts.Add($"put back {restored.Count} file{(restored.Count == 1 ? "" : "s")}: {string.Join(", ", restored.Distinct().Select(Path.GetFileName))}");
            if (removed.Count > 0)  parts.Add($"removed {removed.Count} new file{(removed.Count == 1 ? "" : "s")}: {string.Join(", ", removed.Distinct().Select(Path.GetFileName))}");
            if (failed.Count > 0)   parts.Add($"couldn't undo: {string.Join(", ", failed)}");
            return "Undid the file changes from " + (recent.Count == 1 ? "the last reply that changed files" : $"the last {recent.Count} replies that changed files") + ": " + string.Join("; ", parts) + ".";
        }
    }

    internal void Delete() { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }
}
