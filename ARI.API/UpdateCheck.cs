using ARI.Common;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ARI.API;

// Every 0.x release is published as a pre-release while ARI is pre-1.0, so those count too.
public static class UpdateCheck
{
    private const string OWNER = "ari-labz";
    private const string REPO  = "A.R.I";
    private static readonly TimeSpan checkInterval = TimeSpan.FromHours(6);

    private static readonly HttpClient http = new();
    private static readonly SemaphoreSlim gate = new(1, 1);

    public static string ServerVersion { get; } = BuildInfo.Version;
    public  static string? LatestVersion { get; private set; }
    public static bool Outdated { get; private set; }
    private static DateTime lastChecked = DateTime.MinValue;
    private static IReadOnlyDictionary<string, string> latestAssets = new Dictionary<string, string>();

    public static string? AssetUrl(string name) => latestAssets.GetValueOrDefault(name);

    public static async Task EnsureCheckedAsync(bool force = false)
    {
        if (!force && DateTime.UtcNow - lastChecked < checkInterval)
            return;

        await gate.WaitAsync();
        try
        {
            if (!force && DateTime.UtcNow - lastChecked < checkInterval)
                return;

            (string Version, Dictionary<string, string> Assets)? latest = await FetchLatestAsync();
            lastChecked = DateTime.UtcNow;
            if (latest is null)
                // A failed check keeps the last known state.
                return;

            LatestVersion = latest.Value.Version;
            latestAssets = latest.Value.Assets;
            Outdated      = CompareVersions(LatestVersion, ServerVersion) > 0;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(string Version, Dictionary<string, string> Assets)?> FetchLatestAsync()
    {
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get,
                $"https://api.github.com/repos/{OWNER}/{REPO}/releases?per_page=30");
            req.Headers.UserAgent.ParseAdd("ARI-Server/1.0");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");

            // Only needed while the repo is private.
            string? token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.Authorization = new AuthenticationHeaderValue("token", token);

            using HttpResponseMessage res = await http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
                return null;

            await using Stream stream = await res.Content.ReadAsStreamAsync();
            using JsonDocument doc = await JsonDocument.ParseAsync(stream);

            (string Version, Dictionary<string, string> Assets)? best = null;
            foreach (JsonElement r in doc.RootElement.EnumerateArray())
            {
                if (r.TryGetProperty("draft", out JsonElement draft) && draft.GetBoolean())
                    continue;
                string? version = r.TryGetProperty("tag_name", out JsonElement tag) ? tag.GetString()?.TrimStart('v', 'V') : null;
                if (string.IsNullOrEmpty(version))
                    continue;
                bool pre = r.TryGetProperty("prerelease", out JsonElement p) && p.GetBoolean();
                if (pre && !version.StartsWith("0.", StringComparison.Ordinal))
                    continue;
                if (best is not null && CompareVersions(version, best.Value.Version) <= 0)
                    continue;

                Dictionary<string, string> assets = new(StringComparer.OrdinalIgnoreCase);
                if (r.TryGetProperty("assets", out JsonElement list))
                    foreach (JsonElement a in list.EnumerateArray())
                        if (a.GetProperty("name").GetString() is { } n && a.GetProperty("browser_download_url").GetString() is { } u)
                            assets[n] = u;
                best = (version, assets);
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    public static int CompareVersions(string a, string b)
    {
        int[] pa = Parse(a), pb = Parse(b);
        for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            int da = i < pa.Length ? pa[i] : 0;
            int db = i < pb.Length ? pb[i] : 0;
            if (da != db)
                return da - db;
        }
        return 0;

        static int[] Parse(string t) =>
            t.TrimStart('v', 'V')
             .Split('.', '-', '+')
             .Select(s => int.TryParse(s, out int n) ? n : 0)
             .ToArray();
    }
}
