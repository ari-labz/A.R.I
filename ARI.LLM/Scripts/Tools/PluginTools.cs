using ARI.Common;

namespace ARI.LLM;

/// <summary>
/// One tool a plugin brings. <paramref name="Create"/> makes the tool for a conversation, or returns null when it doesn't apply there.
/// <paramref name="Card"/> names how the app's chat draws a call ("messaging" or "closing"); <paramref name="Waits"/> says, from the call's
/// arguments, that Ari is now waiting for someone.
/// </summary>
public sealed record ProvidedTool(string Name, string Description, Func<Thread, Tool?> Create, string? Card = null, Func<string, bool>? Waits = null, bool Pinned = false);

/// <summary>
/// A plugin that adds tools to Ari. The tools belong to the plugin: they exist only while it is switched on and running, and they go from
/// her tool list, and from any conversation that had already loaded them, the moment it stops.
/// </summary>
public interface IToolProvider
{
    IReadOnlyList<ProvidedTool> Tools { get; }

    /// <summary>What the plugin's tools are for, as one line. Shown in her tool list and on the plugin's page.</summary>
    string ToolsDescription { get; }
}

internal static class PluginTools
{
    private static IEnumerable<(IPlugin Plugin, IToolProvider Provider)> Providers() =>
        PluginRegistry.All.Where(p => p is IToolProvider).Select(p => (p, (IToolProvider)p));

    internal static IEnumerable<string> Names => Providers().SelectMany(x => x.Provider.Tools.Select(t => t.Name)).ToList();

    internal static (IPlugin Plugin, ProvidedTool Tool)? Find(string name)
    {
        foreach ((IPlugin plugin, IToolProvider provider) in Providers())
            if (provider.Tools.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } tool) return (plugin, tool);
        return null;
    }

    internal static bool IsProvided(string name) => Find(name) is not null;

    internal static bool IsAvailable(IPlugin plugin) => plugin.Enabled && plugin.State == PluginState.Running;

    /// <summary>Why a plugin's tool can't be used right now, in words she can repeat to the owner.</summary>
    internal static string WhyUnavailable(IPlugin plugin) =>
        !plugin.Enabled ? $"the {plugin.Name} plugin is switched off"
        : plugin.State == PluginState.Error ? $"the {plugin.Name} plugin has a problem ({plugin.Status})"
        : $"the {plugin.Name} plugin isn't running ({plugin.Status ?? "no details"})";

    /// <summary>Each plugin's tools as a group, named after the plugin, for the tool list.</summary>
    internal static Dictionary<string, ToolGroupDef> Groups() =>
        Providers().ToDictionary(x => x.Plugin.Id + "_tools", x => new ToolGroupDef(x.Provider.ToolsDescription, WithCompanions(x.Provider.Tools.Select(t => t.Name)).ToArray()), StringComparer.OrdinalIgnoreCase);

    /// <summary>Core tools a plugin's tool needs beside it. A plugin that makes pictures (generate_image) is no use without present_image to
    /// show them; without it loaded, Ari fell back to sending pictures as downloads (#258).</summary>
    private static IEnumerable<string> WithCompanions(IEnumerable<string> names)
    {
        List<string> list = names.ToList();
        if (list.Contains("generate_image", StringComparer.OrdinalIgnoreCase) && !list.Contains("present_image", StringComparer.OrdinalIgnoreCase))
            list.Add("present_image");
        return list;
    }
}
