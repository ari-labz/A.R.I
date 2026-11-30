using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;

namespace ARI.Common;

public enum PluginSettingType
{
    Text,
    // Never sent to the browser: the panel only learns whether one is saved.
    Secret,
    Toggle,
    // Kept as strings end to end because 64-bit IDs lose precision as JavaScript numbers.
    IdList,
}

// The control panel draws the form from these, so a plugin never ships any UI.
public sealed record PluginSetting(string Key, string Label, PluginSettingType Type, string? Help = null, string? Placeholder = null);

public sealed record PluginAction(string Key, string Label, string Help, bool Confirm = false);

public enum PluginState { Stopped, Running, Error }

// A plugin owns its outside service and its settings; ARI only lists plugins, switches them on and off, and draws their settings.
public interface IPlugin
{
    string Id { get; }
    string Name { get; }
    string Description { get; }
    // "first-party" for the ones that ship with ARI.
    string Author { get; }

    // Null shows a plain letter tile.
    byte[]? Icon { get; }

    // For the read-only code viewer on the plugin's page.
    IReadOnlyDictionary<string, string> Source { get; }

    IReadOnlyList<PluginSetting> Settings { get; }
    IReadOnlyList<PluginAction> Actions { get; }

    bool Enabled { get; }
    PluginState State { get; }
    string? Status { get; }

    // Secrets come back as a bool saying whether one is saved, never as the secret.
    IReadOnlyDictionary<string, object?> GetValues();

    // A blank secret keeps the saved one. Returns null on success, otherwise why not.
    string? SetValues(IReadOnlyDictionary<string, JsonElement> changes, bool callerIsMaster);

    // Returns null on success, otherwise why not.
    Task<string?> StartAsync();
    Task StopAsync();

    Task<string> RunActionAsync(string key);
}

public static class PluginRegistry
{
    private static readonly ConcurrentDictionary<string, IPlugin> plugins = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> order = new();
    private static readonly object listLock = new();

    // Lets anything built from the plugin list, such as the tool groups, refresh.
    public static event Action? Changed;

    public static void Register(IPlugin plugin)
    {
        lock (listLock)
        {
            if (plugins.TryAdd(plugin.Id, plugin))
                order.Add(plugin.Id);
            else
                plugins[plugin.Id] = plugin;
        }
        Changed?.Invoke();
    }

    public static void Unregister(string id)
    {
        lock (listLock)
        {
            if (plugins.TryRemove(id, out _))
                order.Remove(id);
        }
        Changed?.Invoke();
    }

    public static IReadOnlyList<IPlugin> All { get { lock (listLock) return order.Select(id => plugins[id]).ToList(); } }

    public static IPlugin? Find(string id) => plugins.TryGetValue(id, out IPlugin? plugin) ? plugin : null;
}

public static class PluginSource
{
    // A plugin project embeds its sources as EmbeddedResources whose LogicalName starts with "source/".
    public static IReadOnlyDictionary<string, string> Embedded(Assembly assembly)
    {
        SortedDictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);
        foreach (string resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("source/", StringComparison.Ordinal)))
        {
            using Stream? stream = assembly.GetManifestResourceStream(resource);
            if (stream is null)
                continue;

            using StreamReader reader = new(stream);
            files[resource["source/".Length..]] = reader.ReadToEnd();
        }
        return files;
    }
}
