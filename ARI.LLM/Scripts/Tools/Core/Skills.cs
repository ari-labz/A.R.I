using System.Text;
using System.Text.RegularExpressions;

namespace ARI.LLM;

// Skills are how-to notes Ari writes for herself: when she works out how to do something, she saves the steps and reads
// them next time instead of starting again. Plain markdown files, so the owner can read and edit them too.
internal static class SkillStore
{
    internal static string Folder => Path.Combine(Common.Paths.PersistentData, "Skills");
    internal static readonly Regex NameRx = new(@"^[a-z0-9][a-z0-9_-]{1,40}$", RegexOptions.Compiled);

    // Two layouts: Skills/<name>.md (hers), and Skills/<name>/SKILL.md with its own files beside it (the shared SKILL.md format
    // other agents use, which imports arrive in).
    internal static string FolderOf(string name) => Path.Combine(Folder, name);
    internal static string PathOf(string name)
    {
        string inFolder = Path.Combine(FolderOf(name), "SKILL.md");
        return File.Exists(inFolder) ? inFolder : Path.Combine(Folder, name + ".md");
    }
    internal static bool Exists(string name) => File.Exists(PathOf(name));

    internal static List<(string Name, string Description)> All()
    {
        if (!Directory.Exists(Folder))
            return new();
        IEnumerable<(string, string)> flat = new DirectoryInfo(Folder).GetFiles("*.md")
            .Select(f => (Path.GetFileNameWithoutExtension(f.Name), Describe(File.ReadAllText(f.FullName))));
        IEnumerable<(string, string)> folders = new DirectoryInfo(Folder).GetDirectories()
            .Where(d => !d.Name.StartsWith('.') && File.Exists(Path.Combine(d.FullName, "SKILL.md")))
            .Select(d => (d.Name, Describe(File.ReadAllText(Path.Combine(d.FullName, "SKILL.md")))));
        return flat.Concat(folders).OrderBy(x => x.Item1).ToList();
    }

    internal static string Field(string text, string field)
    {
        Match fm = Regex.Match(text, @"^---\s*\n([\s\S]*?)\n---");
        if (!fm.Success)
            return "";
        Match m = Regex.Match(fm.Groups[1].Value, $@"^{field}:\s*(.*)$", RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value.Trim().Trim('"', '\'') : "";
    }

    internal static string Describe(string text) => Field(text, "description");

    internal static string Body(string text) => Regex.Replace(text, @"^---\s*\n[\s\S]*?\n---\s*\n?", "").Trim();

    /// <summary>The note, plus where its files are when it is a folder skill, so she can run its scripts.</summary>
    internal static string Read(string name)
    {
        string body = Body(File.ReadAllText(PathOf(name)));
        string dir = FolderOf(name);
        if (!Directory.Exists(dir))
            return body;
        List<string> files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir, f)).Where(f => f != "SKILL.md").OrderBy(f => f).ToList();
        return files.Count == 0 ? body : body + $"\n\n---\nThis skill's files are in {dir}: {string.Join(", ", files)}. Run its scripts from there with shell.";
    }
}

[Tool("list_skills", "List the how-to notes you've saved for yourself, with what each is for. Check here before starting something you might have done before.", Access = ToolAccess.Read)]
public class ListSkills : Tool
{
    public override string OnValidate() => CallThread is { IsGuarded: false } ? null : "Skills belong to the owner's conversations.";
    public override Task<string> Run()
    {
        List<(string Name, string Description)> all = SkillStore.All();
        return Task.FromResult(all.Count == 0 ? "You haven't saved any skills yet. When you work out how to do something worth repeating, save it with write_skill."
            : string.Join("\n", all.Select(s => $"- {s.Name}: {s.Description}")));
    }
}

[Tool("read_skill", "Read one of your saved how-to notes in full.", Access = ToolAccess.Read)]
public class ReadSkill : Tool
{
    [Param("The skill's name, as list_skills shows it.")]
    public string Name;

    public override string OnValidate() => CallThread is { IsGuarded: false } ? null : "Skills belong to the owner's conversations.";
    public override Task<string> Run()
    {
        string name = (Name ?? "").Trim().ToLowerInvariant();
        return Task.FromResult(SkillStore.NameRx.IsMatch(name) && SkillStore.Exists(name)
            ? SkillStore.Read(name)
            : $"[Error: no skill called '{name}'. Use list_skills to see what you have.]");
    }
}

[Tool("write_skill", "Save, or update, a how-to note for yourself, so you can do this again without working it out from scratch. " +
                     "Write it as steps a capable assistant could follow: what it's for, the commands or tools to use, and the mistakes to avoid. " +
                     "Save one whenever you work out something that took effort, or the user teaches you a way they like things done.")]
public class WriteSkill : Tool
{
    [Param("A short name: lowercase letters, numbers, - and _, e.g. make-xlsx-report.")]
    public string Name;

    [Param("One line on what it's for and when to use it. This is what you'll see in the list.")]
    public string Description;

    [Param("The note itself, in markdown.")]
    public string Content;

    public override string OnValidate()
    {
        if (CallThread is not { IsGuarded: false }) return "Skills belong to the owner's conversations.";
        return SkillStore.NameRx.IsMatch((Name ?? "").Trim().ToLowerInvariant()) ? null : "A skill name uses lowercase letters, numbers, - and _ (2 to 41 characters).";
    }

    public override Task<string> Run()
    {
        string name = Name.Trim().ToLowerInvariant();
        Directory.CreateDirectory(SkillStore.Folder);
        bool existed = SkillStore.Exists(name);
        File.WriteAllText(SkillStore.PathOf(name), $"---\ndescription: {Description.Replace('\n', ' ').Trim()}\n---\n{Content.Trim()}\n");
        return Task.FromResult($"{(existed ? "Updated" : "Saved")} skill '{name}'.");
    }
}

[Tool("delete_skill", "Delete a saved how-to note that's wrong or no longer useful.")]
public class DeleteSkill : Tool
{
    [Param("The skill's name.")]
    public string Name;

    public override string OnValidate() => CallThread is { IsGuarded: false } ? null : "Skills belong to the owner's conversations.";
    public override Task<string> Run()
    {
        string name = (Name ?? "").Trim().ToLowerInvariant();
        if (!SkillStore.NameRx.IsMatch(name) || !SkillStore.Exists(name)) return Task.FromResult($"[Error: no skill called '{name}'.]");
        if (Directory.Exists(SkillStore.FolderOf(name)))
            Directory.Delete(SkillStore.FolderOf(name), true);
        else File.Delete(SkillStore.PathOf(name));
        return Task.FromResult($"Deleted skill '{name}'.");
    }
}
