using System.Text.Json;

namespace ARI.Common;

/// <summary>What the owner has told Ari about each person with an account, put in front of every conversation that person has and never shown to them.</summary>
public static class UserNotes
{
    public const int MAX_CHARS = 2000;

    private static string FilePath => Path.Combine(Paths.PersistentData, "UserNotes.json");
    private static readonly object fileLock = new();
    private static Dictionary<string, string>? notes;

    public static string Get(string? userId)
    {
        if (string.IsNullOrEmpty(userId))
            return "";
        lock (fileLock)
            return Load().GetValueOrDefault(userId, "");
    }

    public static void Set(string userId, string note)
    {
        lock (fileLock)
        {
            Dictionary<string, string> all = new(Load());
            if (note.Trim().Length == 0)
                all.Remove(userId);
            else
                all[userId] = note.Trim();
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
            notes = all;
        }
    }

    private static Dictionary<string, string> Load()
    {
        if (notes is not null)
            return notes;
        // An unreadable file must not be taken for an empty one: the next save would wipe everyone's note.
        return notes = File.Exists(FilePath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? new() : new();
    }
}
