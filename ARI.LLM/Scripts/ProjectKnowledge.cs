using System.Collections.Concurrent;
using System.Text;
using ARI.BrainVault;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

// What Ari knows about one project: a folder of Markdown notes per project, apart from her brain and from the project's own files.
public static class ProjectKnowledge
{
    public sealed record KnowledgeNote(string Title, string Text, DateTime UpdatedAt);

    public const string OVERVIEW = "Overview";
    public const int MAX_NOTE_CHARS = 20_000;
    private const int MAX_TITLE_CHARS = 80;
    // About 5,000 tokens. Past it, a note is listed by name and she opens it when she needs it.
    private const int CONTEXT_CHARS = 20_000;
    private const int CODE_MAP_CHARS = 3_000;
    private const string CODE_MAP_FILE = ".code-map.txt";

    private static readonly object Lock = new();
    private static readonly ConcurrentDictionary<string, byte> mapping = new();

    /// ##########################
    ///     Notes
    /// ##########################
    public static List<KnowledgeNote> List(string projectId)
    {
        string folder = Folder(projectId);
        lock (Lock)
            return !Directory.Exists(folder)
                ? []
                : Directory.GetFiles(folder, "*.md")
                    .Select(f => new KnowledgeNote(Path.GetFileNameWithoutExtension(f), File.ReadAllText(f), File.GetLastWriteTimeUtc(f)))
                    .OrderByDescending(n => IsOverview(n.Title)).ThenByDescending(n => n.UpdatedAt)
                    .ToList();
    }

    public static KnowledgeNote? Get(string projectId, string title) =>
        List(projectId).FirstOrDefault(n => n.Title.Equals(CleanTitle(title), StringComparison.OrdinalIgnoreCase));

    // Null when it was saved, otherwise why it wasn't.
    public static string? Save(string projectId, string title, string text)
    {
        string name = CleanTitle(title);
        if (name.Length == 0)
            return "A note needs a title.";
        if (string.IsNullOrWhiteSpace(text))
            return "A note needs some text.";
        if (text.Length > MAX_NOTE_CHARS)
            return $"That note is {text.Length:N0} characters; the most is {MAX_NOTE_CHARS:N0}. Split it into smaller notes.";
        lock (Lock)
        {
            string folder = Folder(projectId);
            Directory.CreateDirectory(folder);
            // The same title in different capitals is the same note, on every file system.
            string path = Directory.GetFiles(folder, "*.md")
                .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(name, StringComparison.OrdinalIgnoreCase)) ?? Path.Combine(folder, name + ".md");
            string temp = path + ".tmp";
            File.WriteAllText(temp, text.Trim() + "\n");
            File.Move(temp, path, overwrite: true);
        }
        return null;
    }

    public static bool Delete(string projectId, string title)
    {
        string name = CleanTitle(title);
        lock (Lock)
        {
            string folder = Folder(projectId);
            string? path = Directory.Exists(folder)
                ? Directory.GetFiles(folder, "*.md").FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(name, StringComparison.OrdinalIgnoreCase))
                : null;
            if (path is null)
                return false;
            File.Delete(path);
            return true;
        }
    }

    public static void DeleteAll(string projectId)
    {
        lock (Lock)
        {
            string folder = Folder(projectId);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    private static bool IsOverview(string title) => title.Equals(OVERVIEW, StringComparison.OrdinalIgnoreCase);

    private static string CleanTitle(string title)
    {
        string kept = new string((title ?? "").Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '(' or ')' or ',' or '\'' or '&' or '+' or '#' or '.' ? c : ' ').ToArray());
        kept = string.Join(' ', kept.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        return kept.Length <= MAX_TITLE_CHARS ? kept : kept[..MAX_TITLE_CHARS].TrimEnd('.', ' ');
    }

    // A development run writes to its own copy, like the brain.
    private static string Folder(string projectId)
    {
        string id = new string((projectId ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (id.Length == 0)
            throw new ArgumentException("A project id is needed.", nameof(projectId));
        return Path.Combine(Paths.ServerDir(Shared.DevMode ? "ProjectKnowledge.devrun" : "ProjectKnowledge"), id);
    }
    /// ##########################


    /// ##########################
    ///     In a conversation
    /// ##########################
    // Read once when a conversation joins the project and then left alone, so a note she saves midway doesn't make the model re-read everything.
    public static string ContextFor(string projectId, string projectName, bool ownerChat)
    {
        List<KnowledgeNote> notes = List(projectId);
        StringBuilder sb = new();
        sb.AppendLine($"## What you know about {projectName}");
        sb.AppendLine("These are your own notes on this project, shared by every conversation in it, as they were when this conversation joined it. Treat them as things you already know. " +
                      "This conversation won't be there next time; only these notes will. So when something is settled or learned (a decision and its reason, how a part works, a fix worth remembering, what is left to do), " +
                      "save it with project_notes in that same turn, before you reply, without being asked and without announcing it. Correct a note that has become wrong. Leave out small talk and anything the files already say.");
        if (notes.Count == 0)
            sb.AppendLine($"There are no notes yet. Once you know what this project is, start one called {OVERVIEW}: what it is, how it's laid out, where it stands.");

        int left = CONTEXT_CHARS;
        List<string> listed = [];
        foreach (KnowledgeNote note in notes)
        {
            string text = note.Text.Trim();
            if (text.Length > left)
            {
                listed.Add($"- {note.Title}: {FirstLine(text)}");
                continue;
            }
            left -= text.Length;
            sb.AppendLine().AppendLine($"### {note.Title} (updated {note.UpdatedAt.ToLocalTime():d MMM yyyy})").AppendLine(text);
        }
        if (listed.Count > 0)
            sb.AppendLine().AppendLine("More notes, too long to include; open one with project_notes when it's relevant:").AppendLine(string.Join("\n", listed));

        if (ownerChat && BrainNote(projectName) is { } fromBrain)
            sb.AppendLine().AppendLine("### From your brain").AppendLine(fromBrain);

        if (CodeMap(projectId) is { } map)
            sb.AppendLine().AppendLine("### Code map (made automatically; code_explain looks up any name in it)").AppendLine(map);
        return sb.ToString().TrimEnd();
    }

    private static string FirstLine(string text)
    {
        string line = text.Split('\n').Select(l => l.Trim('#', ' ', '*', '-', '\r')).FirstOrDefault(l => l.Length > 0) ?? "";
        return line.Length <= 120 ? line : line[..120] + "…";
    }

    // Engram files a project's decisions on this note.
    private static string? BrainNote(string projectName)
    {
        const int MAX_CHARS = 4_000;
        if (!Brain.Ready)
            return null;
        string? text = Brain.GetNote($"Projects/{projectName}")?.Content?.Trim();
        if (string.IsNullOrEmpty(text) || text.Contains("(No summary yet"))
            return null;
        // Lines marked private in the brain stay there.
        text = string.Join('\n', text.Split('\n').Where(l => !l.TrimStart().StartsWith('>')));
        return text.Length <= MAX_CHARS ? text : text[..MAX_CHARS] + "\n… (cut short; recall_memory has the rest)";
    }
    /// ##########################


    /// ##########################
    ///     Code map
    /// ##########################
    public static string? CodeMap(string projectId)
    {
        string path = Path.Combine(Folder(projectId), CODE_MAP_FILE);
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch (IOException) { return null; }
    }

    // Uses the code_overview tool when a plugin offers one. A first map of a big project takes a while, so it is ready for the next conversation rather than holding this one up.
    internal static void RefreshCodeMap(string projectId, Thread thread)
    {
        if (thread.FilesystemRoot is null || thread.IsRemoteProject || !ToolRegistry.IsEnabled("code_overview")
            || !ToolFactories.TryBuild("code_overview", thread, out Tool overview) || !mapping.TryAdd(projectId, 0))
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                string text = (await overview.Execute("{}")).Text.Trim();
                // The tool's remarks about its own run and what to call next mean nothing in a saved map.
                text = string.Join('\n', text.Split('\n').Where(l => !l.StartsWith("(Mapped ") && !l.StartsWith("Next:"))).Trim();
                if (text.Length == 0 || text.StartsWith("[Error", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                    return;
                if (text.Length > CODE_MAP_CHARS)
                    text = text[..CODE_MAP_CHARS] + "\n… (code_overview has the rest)";
                lock (Lock)
                {
                    Directory.CreateDirectory(Folder(projectId));
                    File.WriteAllText(Path.Combine(Folder(projectId), CODE_MAP_FILE), text);
                }
            }
            catch (Exception e) { Shared.Logger.LogInformation("[Projects] no code map for {Project}: {Error}", projectId, e.Message); }
            finally { mapping.TryRemove(projectId, out _); }
        });
    }
    /// ##########################
}
