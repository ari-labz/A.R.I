using System.Text.Json;
using System.Text.Json.Serialization;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal sealed record ToolGroupDef(
    [property: JsonPropertyName("description")] string   Description,
    [property: JsonPropertyName("tools")]       string[] Tools);

internal static class ToolGroups
{
    private static Dictionary<string, ToolGroupDef> fileGroups = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, ToolGroupDef> AllGroups => fileGroups.Concat(PluginTools.Groups().Where(g => !fileGroups.ContainsKey(g.Key))).ToDictionary(g => g.Key, g => g.Value, StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, ToolGroupDef> activeGroups = new(StringComparer.OrdinalIgnoreCase);

    internal static void Load(string path)
    {
        if (!File.Exists(path))
        {
            Shared.Logger.LogError("[ToolGroups] {Path} not found — no deferred tool groups will be available.", path);
            return;
        }
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        if (doc.RootElement.TryGetProperty("Groups", out JsonElement groupsEl))
            fileGroups = JsonSerializer.Deserialize<Dictionary<string, ToolGroupDef>>(groupsEl.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        Rebuild();
        // A plugin added later brings its tools' group with it.
        PluginRegistry.Changed -= Rebuild;
        PluginRegistry.Changed += Rebuild;
    }

    internal static void Rebuild()
    {
        Dictionary<string, List<string>> members = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ToolGroupDef> baseGroups = AllGroups;
        foreach (string g in baseGroups.Keys)
            members[g] = new();
        foreach (string name in baseGroups.Values.SelectMany(d => d.Tools).Concat(ToolFactories.AllNames()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string? g = ToolRegistry.GroupOverride(name) ?? BaseGroupOf(name);
            if (string.IsNullOrEmpty(g))
                continue;
            if (!members.TryGetValue(g, out List<string>? list))
                members[g] = list = new();
            list.Add(name);
        }
        activeGroups = members.Where(m => m.Value.Count > 0).ToDictionary(
            m => m.Key,
            m => new ToolGroupDef(baseGroups.TryGetValue(m.Key, out ToolGroupDef? d) ? d.Description : "A group you made.", m.Value.ToArray()),
            StringComparer.OrdinalIgnoreCase);
    }

    internal static string? BaseGroupOf(string toolName)
        => AllGroups.FirstOrDefault(g => g.Value.Tools.Contains(toolName, StringComparer.OrdinalIgnoreCase)).Key;

    internal static IEnumerable<string> AllNames() => activeGroups.Keys;
    internal static bool IsShipped(string group) => AllGroups.ContainsKey(group);

    internal static bool TryGet(string name, out ToolGroupDef def) => activeGroups.TryGetValue(name, out def!);

    internal static string? GroupOf(string toolName)
        => activeGroups.FirstOrDefault(g => g.Value.Tools.Contains(toolName, StringComparer.OrdinalIgnoreCase)).Key;

    internal static HashSet<string> AllGroupedToolNames()
        => new(activeGroups.Values.SelectMany(g => g.Tools), StringComparer.OrdinalIgnoreCase);

    internal static string ManifestText()
    {
        List<KeyValuePair<string, ToolGroupDef>> live = activeGroups.Where(g => g.Value.Tools.Any(n => ToolRegistry.IsEnabled(n) && (PluginTools.Find(n) is not { } o || PluginTools.IsAvailable(o.Plugin)))).ToList();
        return live.Count == 0
            ? "No tool groups are currently defined."
            : string.Join("\n", live.Select(g => $"- {g.Key}: {g.Value.Description}"));
    }
}
