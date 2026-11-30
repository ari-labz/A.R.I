using ARI.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ARI.BrainVault;
using ARI.LLM;
using ARI.Voice;
using ARI.VoiceSynthesis;
using ARI.API;
using ARI.Listener;
using ARI.ImageGen;
using ARI.Calendar;

namespace ARI.Core;

public class AriConfig
{
    public ModuleConfigs Modules { get; init; }

    // On, the brain is a throwaway copy made at start, so the real one is never written.
    public bool DevMode { get; init; }

    // On by default: the records are what make an issue found in real use reproducible days later.
    public RecordingConfig Recording { get; init; } = new();

    private static readonly Regex placeholderPattern = new(@"\$\{([A-Za-z0-9_]+)\}", RegexOptions.Compiled);

    // The copy shipped with the build is only a template; the AppData copy is the user's and survives updates.
    public static AriConfig Load()
    {
        if (!File.Exists(Paths.AriConfig))
        {
            Shared.Logger.LogCritical("No AriConfig.json found at {Path} — run ARI once to seed app data, or copy AppDataDefaults/AriConfig.json manually.", Paths.AriConfig);
            throw new Exception($"No AriConfig.json found at {Paths.AriConfig}.");
        }

        string json = File.ReadAllText(Paths.AriConfig);
        json = SubstitutePlaceholders(json);

        AriConfig result = JsonSerializer.Deserialize<AriConfig>(json, readOptions);
        if (result == null)
        {
            Shared.Logger.LogCritical("Failed to deserialise AriConfig.json.");
            throw new Exception("Failed to deserialise AriConfig.json.");
        }

        return result;
    }

    private static string SubstitutePlaceholders(string json)
    {
        Dictionary<string, string> secrets = LoadSecretsEnv();

        return placeholderPattern.Replace(json, match =>
        {
            string key = match.Groups[1].Value;
            if (secrets.TryGetValue(key, out string value))
                return value;

            string envValue = Environment.GetEnvironmentVariable(key);
            if (envValue != null)
                return envValue;

            Shared.Logger.LogWarning($"AriConfig.json references ${{{key}}} but no value was found in secrets.env or the environment.");
            return match.Value;
        });
    }

    private static Dictionary<string, string> LoadSecretsEnv()
    {
        string path = Environment.GetEnvironmentVariable("ARI_SECRETS_PATH") is { Length: > 0 } overridePath
            ? overridePath
            : Paths.Secrets;

        Dictionary<string, string> secrets = new();
        if (!File.Exists(path))
            return secrets;

        foreach (string line in File.ReadAllLines(path))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#"))
                continue;

            int separator = trimmed.IndexOf('=');
            if (separator <= 0)
                continue;

            secrets[trimmed[..separator].Trim()] = trimmed[(separator + 1)..].Trim();
        }

        return secrets;
    }

    private static readonly JsonSerializerOptions readOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling         = JsonCommentHandling.Skip
    };
}

public class ModuleConfigs
{
    public APIConfig API { get; init; } = new();
    public LLMConfig LLM { get; init; } = new();
    public VoiceSynthesisConfig VoiceSynthesis { get; init; } = new();
    public VoiceConfig Voice { get; init; } = new();
    public BrainConfig Brain { get; init; }
    public ListenerConfig Listener { get; init; } = new();
    public ImageGenConfig ImageGen { get; init; } = new();
    public CalendarConfig Calendar { get; init; } = new();
}


