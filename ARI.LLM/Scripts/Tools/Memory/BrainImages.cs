using ARI.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using ARI.BrainVault;

namespace ARI.LLM;

// The brain stays Markdown. A picture is kept as a file in Images/ and lives in a note as ![[Images/name.png]] with a caption under it,
// so search and Recall find it by its words and only open the picture itself when it is needed.
internal static class BrainImages
{
    internal static string Folder => Path.Combine(Brain.VaultRoot, Brain.IMAGES_FOLDER);

    internal static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp"           => "image/webp",
        ".gif"            => "image/gif",
        _                 => "image/png",
    };

    // Accepts "Images/x.png", "x.png" or the whole "![[Images/x.png]]".
    internal static string? Find(string reference)
    {
        Match embed = Regex.Match(reference, @"\[\[([^\]|]+)");
        string name = Path.GetFileName((embed.Success ? embed.Groups[1].Value : reference).Trim());
        if (name.Length == 0 || !Brain.IsImageTarget(name))
            return null;
        string path = Path.Combine(Folder, name);
        return File.Exists(path) ? path : null;
    }

    private static readonly HashSet<string> pictureTools = new(StringComparer.OrdinalIgnoreCase) { "present_image", "read_file", "edit_image", "generate_image", "generate_video", "deliver_file" };
    private static readonly Regex inArgs = new("(?<=\")[^\"\\\\]+?\\.(?:png|jpe?g|webp|gif)(?:\\]\\])?(?=\")", RegexOptions.IgnoreCase);

    /// <summary>Lets every tool that takes a picture take one from the brain, by its path in the note or just its name. It gets a working copy, so the one in the brain never changes.</summary>
    internal static string ForTool(string tool, string argsJson, Thread thread)
    {
        if (!pictureTools.Contains(tool) || !Brain.Ready || !thread.HasMemoryAccess || thread.IsGuarded)
            return argsJson;
        return inArgs.Replace(argsJson, m =>
        {
            // The conversation's own file of that name comes first.
            if (Find(m.Value) is not { } path || FindInConversation(thread, thread.Key, m.Value) is not null
                || (thread.FilesystemRoot is { } root && !Path.IsPathRooted(m.Value) && File.Exists(Path.Combine(root, m.Value))))
                return m.Value;
            string folder = Paths.ScratchpadDir(thread.Key), copy = Path.Combine(folder, Path.GetFileName(path));
            Directory.CreateDirectory(folder);
            File.Copy(path, copy, overwrite: true);
            // Reading is kept inside the chat's own folder, so a name is enough there and a full path elsewhere.
            bool inRoot = thread.FilesystemRoot is { } r && Path.GetFullPath(r).TrimEnd('/') == Path.GetFullPath(folder).TrimEnd('/');
            return JsonEncodedText.Encode(inRoot ? Path.GetFileName(copy) : copy, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        });
    }

    // Only pictures the conversation itself made or was sent: the scratchpads of that thread and its parents.
    internal static string? FindInConversation(Thread? thread, string? threadKey, string image)
    {
        string name = Path.GetFileName(image.Trim());
        if (name.Length == 0 || !Brain.IsImageTarget(name))
            return null;
        List<string> folders = new();
        if (threadKey is { Length: > 0 })
            folders.Add(Paths.ScratchpadDir(threadKey));
        for (Thread? t = thread; t is not null; t = t.Parent)
        {
            folders.Add(Paths.ScratchpadDir(t.Key));
            if (t.FilesystemRoot is { } root && root.StartsWith(Paths.ServerDir("Scratchpad"), StringComparison.OrdinalIgnoreCase))
                folders.Add(root);
        }
        return folders.Select(f => Path.Combine(f, name)).FirstOrDefault(File.Exists);
    }

    internal static string SafeName(string wanted, string extension)
    {
        string stem = Regex.Replace(Path.GetFileNameWithoutExtension(wanted.Trim()), @"[^A-Za-z0-9 _.'-]+", "").Trim();
        if (stem.Length == 0)
            stem = $"image-{DateTime.Now:yyyyMMdd-HHmmss}";
        string name = stem + extension.ToLowerInvariant();
        for (int i = 2; File.Exists(Path.Combine(Folder, name)); i++)
            name = $"{stem} {i}{extension.ToLowerInvariant()}";
        return name;
    }
}


/// ##########################
///     save_image
/// ##########################
internal sealed class SaveImage(Thread? thread = null, string? conversationKey = null) : Tool
{
    internal override string Name => "save_image";

    internal override object Schema => new
    {
        type     = "function",
        function = new
        {
            name        = "save_image",
            description = "Keep a picture from this conversation in the brain, inside a note. Use it when the owner asks you to save or remember a picture, or one is plainly meant to be kept (a reference of how you look, a photo they want remembered). " +
                          "The picture is copied into the brain's Images folder and added to the note as ![[Images/name.png]] with the caption under it. The caption is what search finds and what you read later without opening the picture, so describe what is in it concretely. The note must already exist (create_memory first if needed). Commits immediately.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    image          = new { type = "string", description = "The picture's file name as it appeared in the conversation, e.g. ari-20261210-194515-928.png." },
                    note           = new { type = "string", description = "The note to put it in, e.g. 'Topics/ARI's Appearance'." },
                    caption        = new { type = "string", description = "One or two sentences saying what the picture shows and why it is kept." },
                    name           = new { type = "string", description = "Short file name for it in the brain, without extension, e.g. 'ARI reference 2026-12-10'." },
                    commit_message = new { type = "string", description = "One line: what was saved and why." }
                },
                required = new[] { "image", "note", "caption", "commit_message" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        if (!Brain.Ready)
            return Task.FromResult<ToolResult>("Brain is not available right now.");
        JsonElement a;
        try { a = JsonDocument.Parse(argsJson).RootElement; }
        catch { return Task.FromResult<ToolResult>("Error: could not parse arguments."); }
        string Str(string p) => a.TryGetProperty(p, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() ?? "" : "";

        string image = Str("image"), noteName = Str("note"), caption = Str("caption"), wanted = Str("name"), message = Str("commit_message");
        if (image.Length == 0 || noteName.Length == 0 || caption.Length == 0 || message.Length == 0)
            return Task.FromResult<ToolResult>("Error: image, note, caption and commit_message are all required.");
        if (!Brain.IsImageTarget(image))
            return Task.FromResult<ToolResult>($"Error: only pictures can be kept in the brain ({string.Join(", ", Brain.ImageExtensions)}).");
        if (Brain.GetNote(noteName) is not { } note)
            return Task.FromResult<ToolResult>($"Error: no note named '{noteName}'. Create it first with create_memory, or pick the note it belongs on.");
        if (BrainImages.FindInConversation(thread, conversationKey, image) is not { } source)
            return Task.FromResult<ToolResult>($"Error: '{image}' isn't among this conversation's pictures. Use the exact file name it was shown or saved under.");

        Directory.CreateDirectory(BrainImages.Folder);
        string fileName = BrainImages.SafeName(wanted.Length > 0 ? wanted : Path.GetFileNameWithoutExtension(image), Path.GetExtension(source));
        File.Copy(source, Path.Combine(BrainImages.Folder, fileName));
        string link = $"{Brain.IMAGES_FOLDER}/{fileName}";

        string body = note.Content.TrimEnd() + $"\n\n![[{link}]]\n*{caption.Replace("\n", " ")}*\n";
        try { Brain.EditNote(note.Name, body, []); }
        catch (Exception ex)
        {
            File.Delete(Path.Combine(BrainImages.Folder, fileName));
            return Task.FromResult<ToolResult>($"Failed to add it to '{note.Name}': {ex.Message}");
        }
        string commit = BrainGit.Commit(Brain.VaultRoot, message, note.Path, link);
        return Task.FromResult<ToolResult>($"Saved as ![[{link}]] in '{note.Title}'.\n{commit}");
    }
}
/// ##########################
