using System.Text.Json;

namespace ARI.LLM;

internal sealed class SearchVault : Tool
{
    private readonly FileSystem fs;
    internal SearchVault(FileSystem fs) => this.fs = fs;

    internal override string     Name   => "search_vault";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "search_vault",
            description = "Search this project's notes with a regular expression (.NET regex), matched against note content. Case-insensitive. Returns matching lines with note path and line number.",
            parameters  = new
            {
                type       = "object",
                properties = new { query = new { type = "string", description = "Regular expression to search for, e.g. 'chapter \\d+' or a plain word/phrase." } },
                required   = new[] { "query" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        string query;
        try { query = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement.GetProperty("query").GetString() ?? ""; }
        catch { query = ""; }
        if (query.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'query' is required.");

        string forwardedArgs = JsonSerializer.Serialize(new { pattern = query, glob = "*.md", ignore_case = true });
        return fs.Search(forwardedArgs).AsToolResult();
    }

    internal override Func<string, string>? Display => _ => "<!--ari-tool-start:search_vault:vault-->";
}
