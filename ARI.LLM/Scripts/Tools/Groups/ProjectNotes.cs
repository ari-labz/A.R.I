using System.Text.Json;

namespace ARI.LLM;

// Ari's side of a project's knowledge base.
internal sealed class ProjectNotes(string projectId) : Tool
{
    internal override string     Name   => "project_notes";
    internal override ToolAccess Access => ToolAccess.Write;
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "project_notes",
            description = "Your notes on the project this conversation is in, shared by every conversation in it. For what you learn about the project; people and everything else belong in your brain. " +
                          "save writes a whole note (the same title replaces it, so include what should stay); add puts lines at the end of one; read opens one; list names them all; delete removes one.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "list", "read", "save", "add", "delete" } },
                    title  = new { type = "string", description = $"The note's title, one subject each, e.g. \"{ProjectKnowledge.OVERVIEW}\", \"Save system\", \"To do\"." },
                    text   = new { type = "string", description = "For save and add: Markdown, short and factual." },
                },
                required   = new[] { "action" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson) => Task.FromResult<ToolResult>(Run(argsJson));

    private string Run(string argsJson)
    {
        JsonElement args;
        try { args = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement; }
        catch (JsonException) { return "[Error: the arguments aren't valid JSON.]"; }
        string Str(string key) => args.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        string action = Str("action").ToLowerInvariant(), title = Str("title"), text = Str("text");

        if (action == "list")
        {
            List<ProjectKnowledge.KnowledgeNote> notes = ProjectKnowledge.List(projectId);
            return notes.Count == 0 ? "No notes on this project yet." : string.Join("\n", notes.Select(n => $"- {n.Title} ({n.Text.Length:N0} characters, updated {n.UpdatedAt.ToLocalTime():d MMM yyyy})"));
        }
        if (title.Length == 0)
            return "[Error: give the note's title.]";
        ProjectKnowledge.KnowledgeNote? existing = ProjectKnowledge.Get(projectId, title);
        switch (action)
        {
            case "read":
                return existing?.Text ?? $"[No note called \"{title}\". list shows them all.]";
            case "delete":
                return ProjectKnowledge.Delete(projectId, title) ? $"Deleted \"{title}\"." : $"[No note called \"{title}\".]";
            case "save" or "add":
                string whole = action == "add" && existing is not null ? existing.Text.TrimEnd() + "\n" + text : text;
                if (text.Length == 0)
                    return "[Error: give the text.]";
                return ProjectKnowledge.Save(projectId, title, whole) is { } problem ? $"[Error: {problem}]" : $"Saved \"{title}\".";
            default:
                return "[Error: action is list, read, save, add or delete.]";
        }
    }
}
