using System.Text.Json;
using System.Text.Json.Serialization;

namespace ARI.Common;

public enum CommitIdentity { Author, CoAuthor }

// Filled by the OAuth device flow, so nobody ever types or pastes a token.
public sealed class GitHubSettings
{
    // Not secret: it identifies the OAuth app, so it is kept across reconnects.
    public string ClientId { get; set; } = "";

    // Secret: never sent to the browser, which only learns whether an account is connected.
    public string AccessToken { get; set; } = "";

    // For display only, never used to sign in.
    public string Login { get; set; } = "";

    // Applies to every repo she commits in; it sits here because the GitHub page is where the owner manages git.
    [JsonConverter(typeof(JsonStringEnumConverter<CommitIdentity>))]
    public CommitIdentity CommitAs { get; set; } = CommitIdentity.Author;
}

// Read fresh on every call, so connecting or disconnecting takes effect at once.
public static class GitHubStore
{
    private static readonly string settingsFile = Path.Combine(Paths.PersistentData, "GitHub.json");
    private static readonly object fileLock = new();
    private static readonly JsonSerializerOptions jsonOptions = new() { WriteIndented = true };

    public static GitHubSettings Get()
    {
        lock (fileLock)
        {
            try
            {
                if (!File.Exists(settingsFile))
                    return new GitHubSettings();
                return JsonSerializer.Deserialize<GitHubSettings>(File.ReadAllText(settingsFile), jsonOptions) ?? new GitHubSettings();
            }
            catch { return new GitHubSettings(); }
        }
    }

    public static void Set(GitHubSettings settings)
    {
        lock (fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
            File.WriteAllText(settingsFile, JsonSerializer.Serialize(settings, jsonOptions));
            Protect();
        }
    }

    // The Client ID is kept: it belongs to the app registration, not to one connection.
    public static void Disconnect()
    {
        GitHubSettings settings = Get();
        settings.AccessToken = "";
        settings.Login = "";
        Set(settings);
    }

    // Null means call GitHub unsigned, which reaches public repos only.
    public static string? ResolveToken() => Get().AccessToken is { Length: > 0 } token ? token : null;

    // The file holds the token in plain text; on Windows it inherits the user's own ACL instead.
    private static void Protect()
    {
        if (OperatingSystem.IsWindows())
            return;

        try { File.SetUnixFileMode(settingsFile, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch { }
    }
}
