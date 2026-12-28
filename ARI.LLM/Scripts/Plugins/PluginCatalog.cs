using System.Security.Cryptography;
using System.Text.Json;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

public sealed record CatalogVersion(string Version, string Url, string Sha256, long? Size = null, string? Changelog = null, string? Date = null);

public sealed record CatalogPlugin(string Id, string Name, string Description, string? Author, string? Icon, string? Repo, bool Featured, List<CatalogVersion> Versions);

public sealed record CatalogFile(string? Name, List<CatalogPlugin> Plugins);

public sealed record CatalogEntry(CatalogPlugin Plugin, string Source, bool Installed, string? InstalledVersion, bool UpdateAvailable);

public sealed record PluginUpdate(string Id, string Name, string From, string To, string? Error = null);

public static class PluginCatalog
{
    public const string DEFAULT_URL = "https://raw.githubusercontent.com/ari-labz/A.R.I-Plugins/main/catalog.json";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private static readonly JsonSerializerOptions json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private static readonly SemaphoreSlim gate = new(1, 1);
    private static (DateTime At, List<CatalogEntry> Entries, List<string> Errors)? cache;

    private static string SourcesFile => Path.Combine(Paths.PersistentData, "plugin_catalogs.json");

    public static List<string> Sources()
    {
        List<string> extra = new();
        try { if (File.Exists(SourcesFile)) extra = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(SourcesFile)) ?? new(); } catch { }
        return new[] { DEFAULT_URL }.Concat(extra.Where(s => !string.Equals(s, DEFAULT_URL, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    // The default one is always there.
    public static string? SetExtraSources(IEnumerable<string> urls)
    {
        List<string> clean = new();
        foreach (string raw in urls.Select(u => u.Trim()).Where(u => u.Length > 0))
        {
            if (!(raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(raw)))
                return $"\"{raw}\" isn't an https address or a full file path.";
            if (!clean.Contains(raw, StringComparer.OrdinalIgnoreCase))
                clean.Add(raw);
        }
        File.WriteAllText(SourcesFile, JsonSerializer.Serialize(clean, json));
        cache = null;
        return null;
    }

    public static List<string> ExtraSources() => Sources().Skip(1).ToList();

    public static async Task<(List<CatalogEntry> Entries, List<string> Errors)> LoadAsync(bool refresh)
    {
        await gate.WaitAsync();
        try
        {
            if (!refresh && cache is { } c && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(5))
                return (Annotate(c.Entries), c.Errors);

            List<CatalogEntry> all = new();
            List<string> errors = new();
            foreach (string source in Sources())
            {
                try
                {
                    string text = await ReadTextAsync(source);
                    CatalogFile? file = JsonSerializer.Deserialize<CatalogFile>(text, json);
                    foreach (CatalogPlugin p in file?.Plugins ?? new())
                    {
                        if (string.IsNullOrWhiteSpace(p.Id) || p.Versions is not { Count: > 0 })
                            continue;
                        // The first catalog to list an id wins.
                        if (all.Any(e => e.Plugin.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        all.Add(new CatalogEntry(p with { Icon = Resolve(source, p.Icon), Versions = p.Versions.Select(v => v with { Url = Resolve(source, v.Url) ?? v.Url }).ToList() }, source, false, null, false));
                    }
                }
                catch (Exception e)
                {
                    errors.Add($"{source}: {(e is HttpRequestException ? "couldn't be reached" : e is JsonException ? "isn't a valid catalog" : e.Message)}");
                    Shared.Logger.LogInformation("[PluginCatalog] {Source} failed: {Message}", source, e.Message);
                }
            }
            cache = (DateTime.UtcNow, all, errors);
            return (Annotate(all), errors);
        }
        finally { gate.Release(); }
    }

    private static List<CatalogEntry> Annotate(List<CatalogEntry> entries) => entries
        .Select(e =>
        {
            string? have = PluginRegistry.Find(e.Plugin.Id) is null ? null : (CompiledPlugins.VersionOf(e.Plugin.Id) ?? ScriptPlugins.VersionOf(e.Plugin.Id) ?? "");
            bool installed = PluginRegistry.Find(e.Plugin.Id) is not null;
            return e with { Installed = installed, InstalledVersion = have, UpdateAvailable = installed && !string.IsNullOrEmpty(have) && IsNewer(e.Plugin.Versions[0].Version, have) };
        })
        .OrderByDescending(e => e.Plugin.Featured).ThenBy(e => e.Plugin.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    // A copy newer than the catalog's (one being worked on) is left alone: "updating" it would put the old one back.
    private static bool IsNewer(string offered, string have) =>
        Version.TryParse(offered, out Version? a) && Version.TryParse(have, out Version? b) ? a > b : offered != have;

    public static async Task<List<PluginUpdate>> UpdatesAsync(bool refresh = false) => (await LoadAsync(refresh)).Entries
        .Where(e => e.UpdateAvailable)
        .Select(e => new PluginUpdate(e.Plugin.Id, e.Plugin.Name, e.InstalledVersion!, e.Plugin.Versions[0].Version))
        .ToList();

    private static readonly SemaphoreSlim updating = new(1, 1);

    /// <summary>Updates every plugin that is out of date, one at a time. Each keeps its settings and stays on or off as it was, and one that fails keeps its old version.</summary>
    public static async Task<List<PluginUpdate>> UpdateAllAsync()
    {
        await updating.WaitAsync();
        try
        {
            List<PluginUpdate> done = new();
            foreach (PluginUpdate u in await UpdatesAsync(refresh: true))
            {
                string? error;
                try { error = await InstallAsync(u.Id, u.To); }
                catch (Exception e) { error = e.Message; }
                if (error is null)
                    Shared.Logger.LogInformation("[PluginCatalog] {Name} updated {From} → {To}.", u.Name, u.From, u.To);
                else
                    Shared.Logger.LogWarning("[PluginCatalog] {Name} couldn't be updated to {To}: {Error}", u.Name, u.To, error);
                done.Add(u with { Error = error });
            }
            return done;
        }
        finally { updating.Release(); }
    }

    /// <summary>Says in the log, once ARI is up, which plugins are out of date.</summary>
    public static async Task WarnIfOutdatedAsync()
    {
        try
        {
            List<PluginUpdate> old = await UpdatesAsync(refresh: true);
            if (old.Count > 0)
                Shared.Logger.LogWarning("[PluginCatalog] {Count} plugin{S} out of date: {Names}. Update them on the Plugins page.",
                    old.Count, old.Count == 1 ? " is" : "s are", string.Join(", ", old.Select(u => $"{u.Name} {u.From} → {u.To}")));
        }
        catch (Exception e) { Shared.Logger.LogInformation("[PluginCatalog] Couldn't check for plugin updates: {Message}", e.Message); }
    }

    public static async Task<string?> InstallAsync(string id, string? version)
    {
        (List<CatalogEntry> entries, _) = await LoadAsync(refresh: false);
        CatalogEntry? entry = entries.FirstOrDefault(e => e.Plugin.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            return $"No catalog lists a plugin called {id}.";
        CatalogVersion? v = version is null ? entry.Plugin.Versions[0] : entry.Plugin.Versions.FirstOrDefault(x => x.Version == version);
        if (v is null)
            return $"{entry.Plugin.Name} has no version {version}.";
        if (!v.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !Path.IsPathRooted(v.Url))
            return "That download isn't an https address.";
        if (string.IsNullOrWhiteSpace(v.Sha256))
            return "That version has no checksum, so it can't be checked, and ARI won't install it.";

        string temp = Path.Combine(Path.GetTempPath(), "ari-download-" + Guid.NewGuid().ToString("N") + ".ari");
        try
        {
            try
            {
                await using Stream src = Path.IsPathRooted(v.Url) ? File.OpenRead(v.Url) : await Http.GetStreamAsync(v.Url);
                await using FileStream dst = File.Create(temp);
                await src.CopyToAsync(dst);
            }
            catch (Exception e) { return $"The download failed: {e.Message}"; }

            string actual;
            await using (FileStream check = File.OpenRead(temp)) actual = Convert.ToHexString(await SHA256.HashDataAsync(check));
            if (!actual.Equals(v.Sha256, StringComparison.OrdinalIgnoreCase))
                return "The download doesn't match the checksum in the catalog, so it was thrown away.";

            await using FileStream package = File.OpenRead(temp);
            (string? installed, string? error) = await ScriptPlugins.InstallAsync(package);
            if (error is not null)
                return error;
            if (!string.Equals(installed, entry.Plugin.Id, StringComparison.OrdinalIgnoreCase))
                return $"The package is for \"{installed}\", not {entry.Plugin.Id}.";
            return null;
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    private static async Task<string> ReadTextAsync(string source) =>
        Path.IsPathRooted(source) ? await File.ReadAllTextAsync(source) : await Http.GetStringAsync(source);

    // Lets a catalog be moved with its files.
    private static string? Resolve(string source, string? link)
    {
        if (string.IsNullOrWhiteSpace(link))
            return null;
        if (link.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || link.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(link))
            return link;
        return Path.IsPathRooted(source)
            ? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, link))
            : new Uri(new Uri(source), link).ToString();
    }
}
