using System.Diagnostics;
using System.Text.Json;

namespace ARI.LLM;

/// <summary>An isolated subagent works in its own git worktree on its own branch, so two agents (or an agent and Ari) never edit the
/// same files at once. Its changes come back only when merged, which the owner approves.</summary>
internal static class AgentWorktrees
{
    // File tools are rebuilt for the worktree; anything that runs commands isn't given, since it would act on the main folder.
    internal static readonly HashSet<string> Rebuilt = new(StringComparer.Ordinal)
        { "preview_file", "read_file", "list_directory", "search_files", "find_files", "edit_file", "edit_files", "write_file", "git", "build_project" };
    internal static readonly HashSet<string> NotInWorktree = new(StringComparer.Ordinal) { "shell", "shell_job", "run_code", "ssh" };

    internal static async Task<(string? Path, string? Branch, string? Error)> Create(string repoRoot, string parentKey, int id)
    {
        (int code, string top) = await Git(repoRoot, "rev-parse", "--show-toplevel");
        if (code != 0) return (null, null, "isolated needs the bound folder to be a git repository");
        top = top.Trim();
        string tag    = new string(parentKey.Where(char.IsLetterOrDigit).TakeLast(8).ToArray());
        string branch = $"ari/agent-{tag}-{id}";
        string path   = System.IO.Path.Combine(ARI.Common.Paths.ServerDir("Worktrees"), $"{tag}-{id}");
        if (Directory.Exists(path)) await Remove(top, path, branch);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        (code, string output) = await Git(top, "worktree", "add", "-b", branch, path, "HEAD");
        if (code != 0) return (null, null, "couldn't make a worktree: " + output.Trim());
        // The agent sees the same subfolder of the repo the conversation is bound to.
        string sub = System.IO.Path.GetRelativePath(top, repoRoot);
        return (sub == "." ? path : System.IO.Path.Combine(path, sub), branch, null);
    }

    /// <summary>Commits whatever the agent left uncommitted on its branch, and describes the change against where it started.</summary>
    internal static async Task<string> Summarise(string worktree, string branch)
    {
        await Git(worktree, "add", "-A");
        await Git(worktree, "-c", "user.name=ARI", "-c", "user.email=ari@localhost", "commit", "-q", "-m", "Agent work");
        // Where the branch started: the oldest entry in its reflog is the commit it was made from.
        (_, string reflog) = await Git(worktree, "reflog", "show", "--format=%H", branch);
        string start = reflog.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "HEAD";
        (_, string stat) = await Git(worktree, "diff", "--stat", $"{start}..HEAD");
        (_, string log)  = await Git(worktree, "log", "--oneline", "-5", $"{start}..{branch}");
        return stat.Trim().Length == 0 ? "It made no file changes." : $"Its changes are on branch {branch}:\n{stat.Trim()}\nRecent commits:\n{log.Trim()}";
    }

    internal static async Task<string> Merge(string repoRoot, string worktree, string branch)
    {
        await Summarise(worktree, branch);
        (int code, string output) = await Git(repoRoot, "merge", "--no-ff", "--no-edit", branch);
        if (code != 0)
        {
            await Git(repoRoot, "merge", "--abort");
            return $"[Error: merging {branch} hit conflicts, so nothing was changed: {output.Trim()}. Resolve by hand, or discard the agent's work.]";
        }
        await Remove(repoRoot, worktree, branch);
        return $"Merged {branch} into the current branch and removed its worktree.";
    }

    internal static async Task Remove(string repoRoot, string worktree, string branch)
    {
        await Git(repoRoot, "worktree", "remove", "--force", worktree);
        await Git(repoRoot, "branch", "-D", branch);
        try { if (Directory.Exists(worktree)) Directory.Delete(worktree, true); } catch { }
    }

    private static async Task<(int, string)> Git(string cwd, params string[] args)
    {
        ProcessStartInfo psi = ProcessRunner.Prepare(new ProcessStartInfo("git"), cwd);
        foreach (string a in args) psi.ArgumentList.Add(a);
        ProcessRunner.Result r = await ProcessRunner.Run(psi, TimeSpan.FromSeconds(120), CancellationToken.None);
        return (r.ExitCode, r.Output);
    }
}

/// <summary>merge_agent_work / discard_agent_work: bring an isolated agent's branch into the project (owner approves), or throw it away.</summary>
internal sealed class AgentWorkTool(Thread parent, bool merge) : Tool
{
    internal override string Name => merge ? "merge_agent_work" : "discard_agent_work";

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name = Name,
            description = merge
                ? "Merge an isolated agent's finished work (its branch) into the project. The owner sees what changed and approves first. Read its report before merging."
                : "Throw away an isolated agent's work: removes its worktree and branch.",
            parameters = new { type = "object", properties = new { id = new { type = "integer", description = "The agent's id." } }, required = new[] { "id" } }
        }
    };

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        int id = 0;
        try { using JsonDocument d = JsonDocument.Parse(argsJson); id = d.RootElement.GetProperty("id").GetInt32(); } catch { return "[Error: give the agent's id.]"; }
        if (SubagentManager.Find(parent, id) is not { Worktree: { } wt, Branch: { } branch } run) return $"[Error: agent {id} has no isolated work.]";
        if (!run.Finished) return $"[Error: agent {id} is still running. Wait for it first.]";
        if (parent.FilesystemRoot is not { } root) return "[Error: this conversation has no project bound.]";
        if (!merge)
        {
            await AgentWorktrees.Remove(root, wt, branch);
            run.Worktree = null;
            return $"Discarded agent {id}'s work.";
        }
        string summary = await AgentWorktrees.Summarise(wt, branch);
        if (await ToolApprovals.DecideAsync(parent, $"Merge agent {id}'s work", summary) == ApprovalDecision.Deny)
            return "The owner didn't approve the merge, so nothing changed. Ask what they want done with it.";
        string result = await AgentWorktrees.Merge(root, wt, branch);
        if (!result.StartsWith("[Error", StringComparison.Ordinal)) run.Worktree = null;
        return result;
    }
}
