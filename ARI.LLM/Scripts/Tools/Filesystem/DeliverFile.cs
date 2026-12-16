using System.Text.Json;
using ARI.Common;

namespace ARI.LLM;

internal sealed class DeliverFile : Tool
{
    private readonly Thread thread;
    private string threadKey => thread.Key;
    internal DeliverFile(Thread thread) => this.thread = thread;

    internal override string Name => "deliver_file";

    internal override object Schema => new
    {
        type     = "function",
        function = new
        {
            name        = "deliver_file",
            description =
                "Give the user a downloadable copy of a file you have already made (with write_file or a document tool such as write_docx, write_xlsx, write_pdf or write_pptx). Pass the "
              + "file's path relative to the project root. A download card appears in your reply; on a chat service such as Discord the file is sent as an attachment. To show a picture, use present_image instead. Write the file "
              + "first; this only surfaces an existing file, it does not create one. Deliver first, then say what is in it once, in your final reply.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    path = new { type = "string", description = "Path to the file to deliver, relative to the project root (the file you wrote with write_file)." }
                },
                required   = new[] { "path" }
            }
        }
    };

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        string path = ExtractPath(argsJson);
        if (path.Length == 0)
            return "No path given — pass the path of the file to deliver.";

        // A chat service has no app to show a download card, so the file goes there as an attachment.
        if (thread.Medium == ThreadMedium.Channel)
        {
            if (Find(path) is not { } file)
                return $"No file at '{path}' in the project or the scratchpad.";
            if (Modules.Llm is not LLMModule llm)
                return "Couldn't send the file — the language model module isn't running.";
            string? failure = await llm.Channels.SendFile(thread, file, null);
            return failure is null
                ? $"Sent {Path.GetFileName(file)} to the user as an attachment. If you have already said what is in it, stop here and do not say it again."
                : $"Couldn't send the file: {failure}";
        }
        return $"Delivered {Path.GetFileName(path)} to the user as a download. They can see it now: if you have already said what is in it, stop here and do not say it again.";
    }

    // The project comes first, then the chat's scratchpad, where pictures and attachments are saved.
    private string? Find(string path)
    {
        if (Path.IsPathRooted(path))
            return File.Exists(path) ? path : null;
        string[] places = thread.FilesystemRoot is { } root
            ? [Path.Combine(root, path), Path.Combine(Paths.ScratchpadDir(thread.Key), path)]
            : [Path.Combine(Paths.ScratchpadDir(thread.Key), path)];
        return places.FirstOrDefault(File.Exists);
    }

    internal override Func<string, string>? Display => args =>
    {
        string path = ExtractPath(args);
        string safe = path.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("--", "&#45;&#45;");
        return $"<!--ari-file:{threadKey}:{safe}-->";
    };

    private static string ExtractPath(string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            return (doc.RootElement.TryGetProperty("path", out JsonElement p) ? p.GetString() : null)?.Trim('"', '\'', ' ') ?? "";
        }
        catch { return ""; }
    }
}
