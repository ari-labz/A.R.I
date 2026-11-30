namespace ARI.Common;

// Only the owner's own additions live here: what she can do is generated from her real tools each conversation, so it can't go stale.
public static class CapabilitiesStore
{
    private const int LEGACY_DEFAULT_MAX_ITEMS = 9;

    private static readonly string capabilitiesFile = Path.Combine(Paths.PersistentData, "Capabilities.md");
    private static readonly object fileLock = new();

    public static string Get()
    {
        lock (fileLock)
        {
            try
            {
                if (!File.Exists(capabilitiesFile))
                    return "";

                string text = File.ReadAllText(capabilitiesFile);
                return IsLegacyDefault(text) ? "" : text;
            }
            catch { return ""; }
        }
    }

    public static void Set(string? text)
    {
        lock (fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(capabilitiesFile)!);
            File.WriteAllText(capabilitiesFile, text ?? "");
        }
    }

    // Older installs saved the old default with "master" or "owner", so it is matched on its key lines rather than byte for byte.
    private static bool IsLegacyDefault(string text)
    {
        string trimmed = text.Trim();
        return trimmed.StartsWith("You are capable of, once the relevant tool is loaded:", StringComparison.Ordinal)
            && trimmed.Contains("Never tell the", StringComparison.Ordinal)
            && trimmed.Contains("you can. If a tool isn't loaded yet", StringComparison.Ordinal)
            && trimmed.Split('\n').Count(line => line.StartsWith("- ")) <= LEGACY_DEFAULT_MAX_ITEMS;
    }
}
