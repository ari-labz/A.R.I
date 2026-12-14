using System.Text.Json;

namespace ARI.LLM;

// The one thing a dream may write: a question for later, never the brain itself.
internal sealed class SaveQuestion : Tool
{
    internal override string     Name   => "save_question";
    internal override ToolAccess Access => ToolAccess.Read;

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "save_question",
            description = "Save a question about a gap you found in your brain (someone you barely know anything about, a story left unfinished, a name with no note) " +
                "so a later wake can ask it. Use it for every real gap you find, not just the best one: wake asks one, the rest wait here. " +
                "Don't save what you could answer yourself by reading more.",
            parameters  = new
            {
                type       = "object",
                required   = new[] { "question", "why" },
                properties = new
                {
                    question = new { type = "string", description = "The question as you'd ask your master user, e.g. \"how did you and [Name] meet?\"" },
                    why      = new { type = "string", description = "What you found that makes it a gap: the note and what's missing from it." },
                }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        JsonElement args     = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement;
        string      question = args.TryGetProperty("question", out JsonElement q) ? q.GetString() ?? "" : "";
        string      why      = args.TryGetProperty("why",      out JsonElement w) ? w.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(question))
            return Task.FromResult<ToolResult>("question is required.");
        int id = DreamQuestions.Add(question, why);
        return Task.FromResult<ToolResult>($"Saved as question {id}. When you wake to ask it, pass asks={id}.");
    }
}
