using System.Text.Json;

namespace ARI.LLM;

internal sealed class SwitchPipeline : Tool
{
    private readonly Thread thread;
    internal SwitchPipeline(Thread thread) => this.thread = thread;

    internal override string     Name   => "switch_pipeline";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "switch_pipeline",
            description = "Move this whole conversation to the Code pipeline, history included, when the user wants code written, changed, " +
                          "fixed, built or tested: a refactor, a bug fix, a new feature, running a build. Do NOT call it for questions " +
                          "about code, explaining or reading files, or planning chat: answer those yourself. It works with or without a " +
                          "project bound. Once switched, the thread stays on Code.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    pipeline = new { type = "string", @enum = new[] { "code" }, description = "The pipeline to move to." },
                    brief    = new { type = "string", description = "An instruction for the coder, who won't see this conversation: what to do, written as a task (\"Fix the login bug in X and show the diff\"), plus every fact from this conversation it needs. Not a summary of the chat." },
                },
                required = new[] { "pipeline" },
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        // Its file tools live on the client's websocket, so they carry over.
        if (thread.HasClientTools)
            return Task.FromResult<ToolResult>("This conversation's project lives on the user's desktop app, which I can't switch from here. " +
                "Tell the user to switch this thread to Code with the pipeline selector.");

        string brief = "";
        try { brief = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement.TryGetProperty("brief", out JsonElement b) ? b.GetString() ?? "" : ""; }
        catch { }

        thread.PendingCoderHandoff = brief;
        return Task.FromResult<ToolResult>("[System: switching pipeline: this thread moves to Code the moment you finish this reply, with the whole conversation. " +
            "Say ONE short line to the user, in your own voice, that this is coding work and you're moving it to Code. " +
            "Do not start the work yourself and do not call any more tools.]");
    }
}
