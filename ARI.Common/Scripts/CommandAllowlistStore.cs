using System.Text.Json;

namespace ARI.Common;

// Shared by the shell tool and the desktop app's run_command in every project and thread; CommandPolicy decides what a key is
// and never lets a dangerous form in, so this only persists the list.
public static class CommandAllowlistStore
{
    private const int MAX_ENTRIES = 1000;
    private const int MAX_KEY_LENGTH = 200;

    private static readonly JsonSerializerOptions writeOptions = new() { WriteIndented = true };
    private static readonly object fileLock = new();
    private static string AllowlistFile => Path.Combine(Paths.PersistentData, "command_allowlist.json");

    public static List<string> Get()
    {
        lock (fileLock)
        {
            try
            {
                return File.Exists(AllowlistFile)
                    ? Clean(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(AllowlistFile)) ?? new())
                    : new();
            }
            catch { return new(); }
        }
    }

    public static List<string> Set(IEnumerable<string>? commands)
    {
        List<string> clean = Clean(commands ?? Enumerable.Empty<string>());
        lock (fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AllowlistFile)!);
            string tempFile = $"{AllowlistFile}.tmp";
            File.WriteAllText(tempFile, JsonSerializer.Serialize(clean, writeOptions));
            File.Move(tempFile, AllowlistFile, overwrite: true);
        }
        return clean;
    }

    public static List<string> Add(string key) => Set(Get().Append(key));

    private static List<string> Clean(IEnumerable<string> commands) =>
        commands.Select(command => (command ?? "").Trim())
                .Where(command => command.Length > 0 && command.Length <= MAX_KEY_LENGTH)
                .Distinct(StringComparer.Ordinal)
                .Take(MAX_ENTRIES)
                .ToList();
}
