using System.IO.Compression;
using System.Text.RegularExpressions;

namespace ARI.LLM;

/// <summary>Brings in a skill written for another agent (the shared SKILL.md format: Claude Code, OpenClaw, Hermes and others) and
/// converts it for Ari: the other agent's tool names become hers, and a note says where it came from. Nothing is saved until the
/// owner has read the converted text and approved it, because it is someone else's text going into her prompt.</summary>
internal static class SkillImport
{
    private static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private const long MAX_BYTES = 5 * 1024 * 1024;

    // Other agents' tool names → Ari's. Matched as whole words, in backticks or plain prose.
    internal static readonly (string From, string To)[] ToolMap =
    {
        ("Bash", "shell"), ("BashOutput", "shell_job"), ("KillShell", "shell_job"), ("exec", "shell"), ("terminal", "shell"),
        ("Read", "read_file"), ("Write", "write_file"), ("Edit", "edit_file"), ("MultiEdit", "edit_files"), ("NotebookEdit", "edit_file"),
        ("Glob", "find_files"), ("Grep", "search_files"), ("LS", "list_directory"),
        ("WebFetch", "fetch_page"), ("WebSearch", "search_web"), ("web_fetch", "fetch_page"), ("web_search", "search_web"),
        ("Task", "spawn_agent"), ("Agent", "spawn_agent"), ("TodoWrite", "todo"), ("read_file", "read_file"),
    };

    internal static string Convert(string text, string source)
    {
        string body = SkillStore.Body(text);
        foreach ((string from, string to) in ToolMap)
        {
            if (from == to)
                continue;
            body = Regex.Replace(body, $@"`{Regex.Escape(from)}`", $"`{to}`");
            body = Regex.Replace(body, $@"\b(the|use|using|with|call|run) {Regex.Escape(from)} tool\b", $"$1 {to} tool", RegexOptions.IgnoreCase);
        }
        body = body.Replace("Claude Code", "ARI").Replace("CLAUDE.md", "the project's notes");
        string name = SkillStore.Field(text, "name");
        string description = SkillStore.Describe(text).Replace('\n', ' ');
        return $"---\nname: {name}\ndescription: {description}\nsource: {source}\nimported: {DateTime.UtcNow:yyyy-MM-dd}\n---\n" +
               "_Imported from another agent's skill; tool names were changed to yours. If a step names a tool you don't have, find yours with tool_docs._\n\n" + body + "\n";
    }

    /// <summary>Fetches the source into a fresh folder: a SKILL.md link, a .zip, a GitHub folder link, or a folder or file on this machine.</summary>
    internal static async Task<string> Fetch(string source, CancellationToken ct)
    {
        string work = Path.Combine(Path.GetTempPath(), "ari-skill-import", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        if (Directory.Exists(source))
        {
            CopyDir(source, work);
            return work;
        }
        if (File.Exists(source))
        {
            if (source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                ZipFile.ExtractToDirectory(source, work);
            else File.Copy(source, Path.Combine(work, "SKILL.md"));
            return work;
        }
        if (!Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) || uri.Scheme != "https")
            throw new InvalidOperationException("Give an https link, or a file or folder on this machine.");

        // github.com/<owner>/<repo>/tree/<branch>/<path> → the repo's zip, then just that folder.
        Match gh = Regex.Match(source, @"^https://github\.com/([^/]+)/([^/]+)/tree/([^/]+)/?(.*)$");
        if (gh.Success)
        {
            string zip = Path.Combine(work, "repo.zip");
            await Download($"https://codeload.github.com/{gh.Groups[1].Value}/{gh.Groups[2].Value}/zip/refs/heads/{gh.Groups[3].Value}", zip, ct);
            string all = Path.Combine(work, "repo");
            ZipFile.ExtractToDirectory(zip, all);
            string root = Directory.GetDirectories(all).Single();
            string sub = Path.Combine(root, gh.Groups[4].Value.TrimEnd('/'));
            if (!Directory.Exists(sub)) throw new InvalidOperationException($"That repository has no folder {gh.Groups[4].Value}.");
            string skill = Path.Combine(work, "skill");
            CopyDir(sub, skill);
            return skill;
        }
        if (source.Contains("github.com/") && source.Contains("/blob/"))
            source = source.Replace("github.com/", "raw.githubusercontent.com/").Replace("/blob/", "/");

        if (source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            string zip = Path.Combine(work, "skill.zip");
            await Download(source, zip, ct);
            string outDir = Path.Combine(work, "skill");
            ZipFile.ExtractToDirectory(zip, outDir);
            return outDir;
        }
        await Download(source, Path.Combine(work, "SKILL.md"), ct);
        return work;
    }

    private static async Task Download(string url, string to, CancellationToken ct)
    {
        using HttpResponseMessage r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        r.EnsureSuccessStatusCode();
        if (r.Content.Headers.ContentLength > MAX_BYTES)
            throw new InvalidOperationException("That is too big for a skill (over 5 MB).");
        await using Stream s = await r.Content.ReadAsStreamAsync(ct);
        await using FileStream f = File.Create(to);
        await s.CopyToAsync(f, ct);
        if (f.Length > MAX_BYTES)
            throw new InvalidOperationException("That is too big for a skill (over 5 MB).");
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(from, f);
            if (rel.Split(Path.DirectorySeparatorChar).Any(p => p is ".git" or "node_modules"))
                continue;
            string dest = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest);
        }
    }

    /// <summary>The folder holding SKILL.md: the top, or the only one below that has it.</summary>
    internal static string? FindSkill(string dir)
    {
        if (File.Exists(Path.Combine(dir, "SKILL.md")))
            return dir;
        List<string> found = Directory.GetFiles(dir, "SKILL.md", SearchOption.AllDirectories).Select(Path.GetDirectoryName).OfType<string>().ToList();
        return found.Count == 1 ? found[0] : null;
    }
}

[Tool("import_skill", "Bring in a skill made for another agent (a SKILL.md, as Claude Code, OpenClaw, Hermes and others use) and convert it for you. " +
                      "Give a link to the SKILL.md, a .zip, a GitHub folder link, or a file or folder on this machine. The owner reads the converted skill and approves it before it is saved. " +
                      "Its scripts come with it; read_skill says where they are.")]
public class ImportSkill : Tool
{
    [Param("Where the skill is: an https link to SKILL.md or a .zip, a github.com/…/tree/… folder link, or a local path.")]
    public string Source;

    [Param("Name to save it under (lowercase, - and _). Defaults to the skill's own name.", Optional = true)]
    public string Name;

    public override string OnValidate() => CallThread is { IsAdminChat: true } ? null : "Only the owner, chatting in the app, can import skills.";

    public override async Task<string> Run()
    {
        string work;
        try { work = await SkillImport.Fetch(Source.Trim(), Cancelled); }
        catch (Exception ex) { return $"[Error: couldn't fetch the skill: {ex.Message}]"; }
        try
        {
            if (SkillImport.FindSkill(work) is not { } dir) return "[Error: no single SKILL.md was found there. Point at the folder of one skill.]";
            string original = await File.ReadAllTextAsync(Path.Combine(dir, "SKILL.md"), Cancelled);
            string name = (string.IsNullOrWhiteSpace(Name) ? SkillStore.Field(original, "name") : Name).Trim().ToLowerInvariant().Replace(' ', '-');
            if (!SkillStore.NameRx.IsMatch(name)) return $"[Error: '{name}' isn't a usable skill name; give one with the name parameter (lowercase letters, numbers, - and _).]";
            string converted = SkillImport.Convert(original, Source.Trim());
            List<string> extras = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f)).Where(f => f != "SKILL.md").ToList();

            string preview = converted + (extras.Count > 0 ? $"\n\n[Files that come with it: {string.Join(", ", extras)}]" : "");
            if (await ToolApprovals.DecideAsync(CallThread!, $"Import the skill \"{name}\"{(SkillStore.Exists(name) ? " (replaces yours)" : "")}", preview) == ApprovalDecision.Deny)
                return "The owner didn't approve this skill, so it wasn't saved. Don't import it another way.";

            string target = SkillStore.FolderOf(name);
            if (Directory.Exists(target))
                Directory.Delete(target, true);
            if (File.Exists(Path.Combine(SkillStore.Folder, name + ".md")))
                File.Delete(Path.Combine(SkillStore.Folder, name + ".md"));
            Directory.CreateDirectory(target);
            foreach (string rel in extras)
            {
                string dest = Path.Combine(target, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(Path.Combine(dir, rel), dest);
            }
            await File.WriteAllTextAsync(Path.Combine(target, "SKILL.md"), converted, Cancelled);
            return $"Imported skill '{name}'{(extras.Count > 0 ? $" with {extras.Count} file(s)" : "")}. Read it with read_skill before using it.";
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(work)!.EndsWith("ari-skill-import") ? work : Path.GetDirectoryName(work)!, true); } catch { } }
    }
}
