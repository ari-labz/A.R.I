using System.Text;
using System.Text.Json;

namespace ARI.LLM;

internal sealed class RequestTools : Tool
{
    private readonly Thread thread;
    internal RequestTools(Thread thread) => this.thread = thread;

    // Loading a tool is not itself a change.
    internal override ToolAccess Access => ToolAccess.Read;
    internal override string Name => "request_tools";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "request_tools",
            description = "Load a tool group OR a single standalone tool by name so it becomes callable. Call list_tools first if you don't already know the name you need.",
            parameters  = new
            {
                type       = "object",
                properties = new { name = new { type = "string", description = "A tool group name (e.g. 'git_tools') or a single tool's own name (e.g. 'get_time')." } },
                required   = new[] { "name" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        string name;
        try { name = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement.GetProperty("name").GetString() ?? ""; }
        catch { name = ""; }

        if (name.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'name' is required.");

        if (ToolGroups.TryGet(name, out ToolGroupDef groupDef))
        {
            (List<Tool> loaded, List<string> unavailable) = ToolFactories.LoadGroup(name, thread);
            if (loaded.Count == 0)
                return Task.FromResult<ToolResult>($"'{name}' isn't available: {ToolFactories.UnavailableReason(unavailable.FirstOrDefault() ?? name, thread)}.");

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Group: {name} — {groupDef.Description}");
            sb.AppendLine("Tools loaded:");
            foreach (Tool tool in loaded)
                sb.AppendLine($"  • {tool.Name} — {tool.SchemaDescription}");
            if (unavailable.Count > 0)
                sb.AppendLine($"Not available here: {string.Join(", ", unavailable.Select(n => $"{n} ({ToolFactories.UnavailableReason(n, thread)})"))}.");
            return Task.FromResult<ToolResult>(sb.ToString().TrimEnd());
        }

        if (ToolFactories.TryBuild(name, thread, out Tool single))
        {
            single.Register(thread);
            return Task.FromResult<ToolResult>($"Tool loaded: {single.Name} — {single.SchemaDescription}");
        }

        return Task.FromResult<ToolResult>(
            ToolFactories.AllNames().Contains(name, StringComparer.OrdinalIgnoreCase)
                ? $"'{name}' isn't available: {ToolFactories.UnavailableReason(name, thread)}."
                : $"Unknown tool or group '{name}'. Call list_tools to see what's available.");
    }
}
