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
    // The closing quote may be escaped: models often send a list as text, "[\"Images/x.png\"]".
    private static readonly Regex inArgs = new("(?<=\")[^\"\\\\]+?\\.(?:png|jpe?g|webp|gif)(?:\\]\\])?(?=\\\\?\")", RegexOptions.IgnoreCase);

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

    private static readonly Regex embeds = new(@"!\[\[([^\]|]+)(\|[^\]]*)?\]\]", RegexOptions.Compiled);

    /// <summary>Copies any conversation picture a note's new text links to into the brain, and points the link at the copy. Says what is wrong when a picture can't be found.</summary>
    internal static string? Keep(Thread? thread, string? conversationKey, ref string text, List<string> added)
    {
        string? problem = null;
        text = embeds.Replace(text, m =>
        {
            string wanted = m.Groups[1].Value.Trim();
            if (problem is not null || !Brain.IsImageTarget(wanted))
                return m.Value;
            string? kept = Find(wanted);
            bool inBrain = wanted.StartsWith(Brain.IMAGES_FOLDER + "/", StringComparison.OrdinalIgnoreCase) && kept is not null;
            string? sent = inBrain ? null : FindInConversation(thread, conversationKey, wanted);
            // The same name can be another picture ("image.png"), so only an identical one is reused.
            if (sent is not null && (kept is null || !File.ReadAllBytes(kept).AsSpan().SequenceEqual(File.ReadAllBytes(sent))))
            {
                Directory.CreateDirectory(Folder);
                kept = Path.Combine(Folder, FreeName(Path.GetFileName(sent)));
                File.Copy(sent, kept);
                added.Add($"{Brain.IMAGES_FOLDER}/{Path.GetFileName(kept)}");
            }
            if (kept is null)
            {
                problem = $"Error: '{wanted}' isn't among this conversation's pictures or in the brain, so nothing was saved. Use the exact file name it was shown or saved under.";
                return m.Value;
            }
            return $"![[{Brain.IMAGES_FOLDER}/{Path.GetFileName(kept)}{m.Groups[2].Value}]]";
        });
        if (problem is not null)
            Discard(added);
        return problem;
    }

    // For a note that couldn't be written after all.
    internal static void Discard(List<string> added)
    {
        foreach (string link in added)
            File.Delete(Path.Combine(Brain.VaultRoot, link));
        added.Clear();
    }

    private static string FreeName(string file)
    {
        string extension = Path.GetExtension(file).ToLowerInvariant();
        string stem = Regex.Replace(Path.GetFileNameWithoutExtension(file), @"[^A-Za-z0-9 _.'-]+", "").Trim();
        if (stem.Length == 0)
            stem = $"image-{DateTime.Now:yyyyMMdd-HHmmss}";
        string name = stem + extension;
        for (int i = 2; File.Exists(Path.Combine(Folder, name)); i++)
            name = $"{stem} {i}{extension}";
        return name;
    }
}
