using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Linq;

namespace ARI.LLM;

internal sealed class WriteFile : Tool
{
    private readonly FileSystem fs;
    // The same per-instance scope guard as EditFile.
    private readonly IReadOnlyCollection<string>? allowedPaths;
    // So a scoped write can create a split-off sibling note.
    private readonly IReadOnlyCollection<string>? allowedPrefixes;
    internal WriteFile(FileSystem fs, IReadOnlyCollection<string>? allowedPaths = null, IReadOnlyCollection<string>? allowedPrefixes = null)
    {
        this.fs = fs;
        this.allowedPaths = allowedPaths;
        this.allowedPrefixes = allowedPrefixes;
    }

    internal override string Name => "write_file";

    internal override object Schema => new
    {
        type     = "function",
        function = new
        {
            name        = "write_file",
            description = "Create a new file, including any missing parent directories. It can't replace an existing file (change those with edit_file), except one you created earlier in this conversation.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    path    = new { type = "string", description = "File path relative to project root" },
                    content = new { type = "string", description = "The full content to write to the file" }
                },
                required = new[] { "path", "content" }
            }
        }
    };

    internal override string? PreCheck(Thread thread, string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.TryGetProperty("path", out JsonElement p) && p.GetString() is { } path)
            {
                // Enforced here, since a model stuck in a loop ignores the description.
                if (fs.GuardsOverwrites && fs.WriteTarget(path) is { } target
                    && File.Exists(target) && !thread.CreatedFiles.Contains(target))
                    return $"[Blocked] '{path}' already exists. Change it with edit_file; write_file only creates new files.";

                if (allowedPaths is null && allowedPrefixes is null)
                    return null;
                bool ok = (allowedPaths?.Any(a => PathScope.Matches(path, a)) ?? false)
                       || (allowedPrefixes?.Any(pre => PathScope.MatchesPrefix(path, pre)) ?? false);
                if (!ok)
                {
                    List<string> allowed = new(allowedPaths ?? Array.Empty<string>());
                    if (allowedPrefixes is not null)
                        allowed.AddRange(allowedPrefixes.Select(pre => $"{pre}*"));
                    return $"[Blocked] This call may only write one of: {string.Join(", ", allowed)}.";
                }
            }
        }
        catch { }
        return null;
    }

    private readonly ConcurrentDictionary<string, string> windows = new();

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        string? path = null;
        string before = "";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            path = doc.RootElement.TryGetProperty("path", out JsonElement p) ? p.GetString() : null;
            if (path is not null)
                try { before = Encoding.UTF8.GetString(await fs.ReadBytes(path)); } catch { /* a new file has nothing before */ }
        }
        catch { }

        ToolResult result = await fs.Write(argsJson).AsMutationResult();
        // She knows what she just wrote, so editing it next doesn't need a read first.
        if (result.Text.StartsWith("Successfully", StringComparison.Ordinal))
            fs.MarkRead(argsJson);

        if (path is not null)
        {
            try { windows[argsJson] = EditWindow.Marker(path, before, Encoding.UTF8.GetString(await fs.ReadBytes(path))); }
            catch { }
            // An error that only shows once the page runs is caught now.
            if (result.Text.StartsWith("Successfully", StringComparison.Ordinal) && Path.GetExtension(path).ToLowerInvariant() is ".html" or ".htm")
            {
                List<string> problems = new();
                try { problems = await BrowserHost.CheckHtml(Encoding.UTF8.GetString(await fs.ReadBytes(path))); } catch { /* no browser available: unchecked */ }
                if (problems.Count > 0)
                    return result.Text + $"\nWhen run, the page has errors: {string.Join("; ", problems)}. Fix them before showing it.";
            }
        }
        return result;
    }

    internal override Func<string, string>? DisplayAfter => args => windows.TryRemove(args, out string? m) ? m : "";

    // So PreCheck lets ARI rewrite her own drafts.
    internal override ToolResult PostRun(Thread thread, string argsJson, ToolResult result)
    {
        if (!result.Text.StartsWith("Successfully wrote", StringComparison.Ordinal) || !result.Text.Contains("(created"))
            return result;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.TryGetProperty("path", out JsonElement p) && p.GetString() is { } path
                && fs.WriteTarget(path) is { } target)
                thread.CreatedFiles.Add(target);
        }
        catch { }
        return result;
    }

    // So the card shows the added lines while it streams.
    internal override Func<string, string>? Display => args =>
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(args);
            JsonElement root = doc.RootElement;
            string file = Path.GetFileName((root.GetProperty("path").GetString() ?? "").Trim()).Replace("--", "&#45;&#45;");
            (int added, _) = DiffCounts.Of(root, contentProp: "content");
            string diff = added > 0 ? $"|+{added}" : "";
            return $"<!--ari-tool-start:write_file:{file}{diff}-->";
        }
        catch { return "<!--ari-tool-start:write_file:file-->"; }
    };
}
