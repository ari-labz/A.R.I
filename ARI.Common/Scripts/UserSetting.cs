using System.Text.Json;
using System.Text.Json.Nodes;

namespace ARI.Common;

// Read on every exchange, so the value is cached after the first read of AriConfig.json.
public sealed class UserSetting
{
    private static readonly JsonDocumentOptions readOptions = new() { CommentHandling = JsonCommentHandling.Skip };
    private static readonly JsonSerializerOptions writeOptions = new() { WriteIndented = true };

    private readonly string section;
    private readonly bool defaultValue;
    private readonly object fileLock = new();
    private bool? cached;

    public UserSetting(string section, bool defaultValue)
    {
        this.section = section;
        this.defaultValue = defaultValue;
    }

    public bool Enabled
    {
        get { lock (fileLock) return cached ??= Read(); }
    }

    public void Set(bool enabled)
    {
        lock (fileLock)
        {
            JsonNode? root = File.Exists(Paths.AriConfig)
                ? JsonNode.Parse(File.ReadAllText(Paths.AriConfig), documentOptions: readOptions)
                : new JsonObject();
            if (root is not JsonObject config)
                throw new InvalidOperationException("AriConfig.json is not a JSON object.");
            if (config[section] is not JsonObject sectionNode)
                config[section] = sectionNode = new JsonObject();

            sectionNode["Enabled"] = enabled;
            File.WriteAllText(Paths.AriConfig, config.ToJsonString(writeOptions));
            cached = enabled;
        }
    }

    private bool Read()
    {
        try
        {
            if (!File.Exists(Paths.AriConfig))
                return defaultValue;

            JsonNode? root = JsonNode.Parse(File.ReadAllText(Paths.AriConfig), documentOptions: readOptions);
            return root?[section]?["Enabled"]?.GetValue<bool>() ?? defaultValue;
        }
        catch { return defaultValue; }
    }
}

// ARI is private first: keeping expired conversations and remembering other people's chats are both opt-in.
public static class UserSettings
{
    public static readonly UserSetting Feedback = new("Feedback", true);
    public static readonly UserSetting PersistedThreads = new("PersistedThreads", false);
    public static readonly UserSetting EngramOthers = new("EngramOthers", false);
}
