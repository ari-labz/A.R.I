using System.Text.Json;
using ARI.Common;

namespace ARI.LLM;

internal sealed record HeldWake(string Content, string Context, string Title, string Topic, DateTime SendAt)
{
    private static readonly object gate = new();
    private static string FilePath => Path.Combine(Paths.PersistentData, "HeldWake.json");

    internal static HeldWake? Current
    {
        get
        {
            lock (gate)
            {
                try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<HeldWake>(File.ReadAllText(FilePath)) : null; }
                catch { return null; }
            }
        }
    }

    internal static void Hold(HeldWake wake)
    {
        lock (gate)
            File.WriteAllText(FilePath, JsonSerializer.Serialize(wake, new JsonSerializerOptions { WriteIndented = true }));
    }

    // So only one caller ever sends it.
    internal static HeldWake? Take()
    {
        lock (gate)
        {
            HeldWake? held = null;
            try { if (File.Exists(FilePath)) held = JsonSerializer.Deserialize<HeldWake>(File.ReadAllText(FilePath)); } catch { }
            try { File.Delete(FilePath); } catch { }
            return held;
        }
    }
}
