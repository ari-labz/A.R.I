using ARI.Common;
using System.Text.Json;
using System;

namespace ARI.LLM;

internal sealed class PresentImage : Tool
{
    private readonly Thread boundThread;
    private string? shownFilename;
    private string? shownThreadKey;

    internal PresentImage(Thread thread) => boundThread = thread;

    internal override string     Name   => "present_image";
    internal override ToolAccess Access => ToolAccess.Write;

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "present_image",
            description = "Show an image to the user: one from the scratchpad, typically one generate_image just saved, or one kept in your brain. " +
                          "Only call this after you've actually looked at the image and are satisfied with it.",
            parameters = new
            {
                type       = "object",
                properties = new
                {
                    filename = new
                    {
                        type        = "string",
                        description = "The scratchpad filename to show (e.g. the one generate_image just gave you), or a picture kept in your brain by its path, e.g. Images/name.png."
                    }
                },
                required = new[] { "filename" }
            }
        }
    };


    internal override async Task<ToolResult> Execute(string args)
    {
        using JsonDocument doc  = JsonDocument.Parse(string.IsNullOrWhiteSpace(args) ? "{}" : args);
        JsonElement        root = doc.RootElement;
        string filename = root.TryGetProperty("filename", out JsonElement fnEl) ? fnEl.GetString() ?? "" : "";
        filename = Path.GetFileName(filename.Trim());

        if (string.IsNullOrWhiteSpace(filename))
            return "A filename is required.";

        string dir  = Paths.ScratchpadDir(boundThread.Key);
        string path = Path.Combine(dir, filename);
        if (!File.Exists(path))
            return $"No file named '{filename}' found in the scratchpad.";

        // A chat service has no app to raise an image event to.
        if (boundThread.Medium == ThreadMedium.Channel)
        {
            if (Modules.Llm is not LLMModule llm)
                return "Couldn't send the image — the language model module isn't running.";
            string? failure = await llm.Channels.SendFile(boundThread, path, null);
            return failure is null
                ? $"'{filename}' has been sent to the user as an attachment."
                : $"Couldn't send the image: {failure}";
        }

        shownFilename  = filename;
        shownThreadKey = boundThread.Key;

        string url = $"/api/v1/threads/{Uri.EscapeDataString(boundThread.Key)}/scratchpad/{Uri.EscapeDataString(filename)}";
        boundThread.RaiseScratchpadFileReady(url);

        return $"'{filename}' has been shown to the user.";
    }

    internal override Func<string, string>? DisplayAfter => _ =>
        shownFilename is not null && shownThreadKey is not null
            ? $"\n<!--ari-image:{shownThreadKey}:{shownFilename}-->"
            : "";
}
