using System.Text.Json;

namespace ARI.LLM;

/// <summary>revert_edits: undo every file change from her last reply (or last few) in this conversation, across all file tools.</summary>
internal sealed class RevertEdits : Tool
{
    private readonly Thread thread;
    internal RevertEdits(Thread thread) => this.thread = thread;

    internal override string Name => "revert_edits";

    internal override object Schema => new
    {
        type     = "function",
        function = new
        {
            name        = "revert_edits",
            description = "Undo the file changes you made in earlier replies of this conversation: every file you wrote, edited, deleted or moved is put back as it was, and files you created are removed. " +
                          "Use it when the user asks you to undo, or when your changes broke something and starting over is cleaner than patching. Changes made in the current reply are not touched. " +
                          "Shell commands that changed files are not covered.",
            parameters  = new
            {
                type       = "object",
                properties = new { replies = new { type = "integer", description = "How many of your past replies that changed files to undo, newest first. Default 1." } },
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        int replies = 1;
        try { using JsonDocument d = JsonDocument.Parse(argsJson.Length > 0 ? argsJson : "{}"); if (d.RootElement.TryGetProperty("replies", out JsonElement r) && r.TryGetInt32(out int n)) replies = n; } catch { }
        return Task.FromResult<ToolResult>(thread.Edits.RevertLast(replies));
    }
}
