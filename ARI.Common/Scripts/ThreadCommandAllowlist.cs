using System.Text.Json;

namespace ARI.Common;

// Scoped to one conversation so approving a language in one chat never silences the prompt in another.
public static class ThreadCommandAllowlist
{
    private const int MAX_ENTRIES = 50;
    private const int MAX_KEY_LENGTH = 100;

    private static readonly JsonSerializerOptions writeOptions = new() { WriteIndented = true };
    private static readonly object fileLock = new();
    private static string AllowlistFile => Path.Combine(Paths.PersistentData, "thread_command_allowlist.json");

    public static bool Contains(string threadKey, string key)
    {
        Dictionary<string, List<string>> keysByThread = Load();
        return keysByThread.TryGetValue(threadKey, out List<string>? keys) && keys.Contains(key, StringComparer.Ordinal);
    }

    public static void Add(string threadKey, string key)
    {
        key = key.Trim();
        if (key.Length == 0 || key.Length > MAX_KEY_LENGTH)
            return;

        lock (fileLock)
        {
            Dictionary<string, List<string>> keysByThread = Load();
            if (!keysByThread.TryGetValue(threadKey, out List<string>? keys))
            {
                keys = new();
                keysByThread[threadKey] = keys;
            }
            if (!keys.Contains(key, StringComparer.Ordinal) && keys.Count < MAX_ENTRIES)
                keys.Add(key);
            Save(keysByThread);
        }
    }

    public static void RemoveThread(string threadKey)
    {
        lock (fileLock)
        {
            Dictionary<string, List<string>> keysByThread = Load();
            if (keysByThread.Remove(threadKey))
                Save(keysByThread);
        }
    }

    private static Dictionary<string, List<string>> Load()
    {
        lock (fileLock)
        {
            try
            {
                if (!File.Exists(AllowlistFile))
                    return new();
                return JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(AllowlistFile)) ?? new();
            }
            catch { return new(); }
        }
    }

    private static void Save(Dictionary<string, List<string>> keysByThread)
    {
        lock (fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AllowlistFile)!);
            string tempFile = $"{AllowlistFile}.tmp";
            File.WriteAllText(tempFile, JsonSerializer.Serialize(keysByThread, writeOptions));
            File.Move(tempFile, AllowlistFile, overwrite: true);
        }
    }
}
