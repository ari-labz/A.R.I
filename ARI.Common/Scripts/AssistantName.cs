using System.Text.Json;
using System.Text.RegularExpressions;

namespace ARI.Common;

// Prompts say {AI} wherever they mean her, so renaming her in the control panel renames her everywhere.
public static class AssistantName
{
    public const string DEFAULT_NAME = "A.R.I";
    public const string DEFAULT_SPOKEN_NAME = "Ari";
    public const string TOKEN = "{AI}";
    public const int MAX_LENGTH = 40;

    private static readonly string namesFile = Path.Combine(Paths.PersistentData, "AssistantName.json");
    private static readonly object fileLock = new();
    private static (string Name, string Spoken)? cached;

    private sealed record Saved(string? Name, string? SpokenName);

    public static string Name => Load().Name;
    // How the name is said, for the voice wake word.
    public static string SpokenName => Load().Spoken;

    // Lets anything built from the names, such as the wake word, follow a change.
    public static event Action? Changed;

    public static string Fill(string text) =>
        text.Contains(TOKEN, StringComparison.Ordinal) ? text.Replace(TOKEN, Name, StringComparison.Ordinal) : text;

    // An empty name goes back to its default. Returns an error, or null when saved.
    public static string? Set(string? name, string? spokenName)
    {
        string written = Clean(name) ?? DEFAULT_NAME;
        string spoken = Clean(spokenName) ?? DEFAULT_SPOKEN_NAME;
        if (written.Length > MAX_LENGTH || spoken.Length > MAX_LENGTH)
            return $"A name can be at most {MAX_LENGTH} characters.";
        if (written.Contains('{') || written.Contains('}') || spoken.Contains('{') || spoken.Contains('}'))
            return "A name can't contain { or }.";

        lock (fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(namesFile)!);
            File.WriteAllText(namesFile, JsonSerializer.Serialize(new Saved(written, spoken)));
            cached = (written, spoken);
        }
        Changed?.Invoke();
        return null;
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : Regex.Replace(value.Trim(), @"\s+", " ");

    private static (string Name, string Spoken) Load()
    {
        lock (fileLock)
        {
            if (cached is { } names)
                return names;

            // A broken file means the defaults.
            try
            {
                if (File.Exists(namesFile) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(namesFile)) is { } saved)
                    return (cached = (Clean(saved.Name) ?? DEFAULT_NAME, Clean(saved.SpokenName) ?? DEFAULT_SPOKEN_NAME)).Value;
            }
            catch { }
            return (cached = (DEFAULT_NAME, DEFAULT_SPOKEN_NAME)).Value;
        }
    }
}
