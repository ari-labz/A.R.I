using System.Text.Json;

namespace ARI.LLM;

internal sealed class GitMulti : Tool
{
    private const int MAX_SCAN_DEPTH = 2;
    private const int MAX_LABEL_CHARS = 60;
    private static readonly HashSet<string> skippedDirs = new(StringComparer.OrdinalIgnoreCase) { "node_modules", "bin", "obj" };

    // Display name to absolute path.
    private readonly Dictionary<string, string> repos;
    // The project folder's own repo, when it is one.
    private readonly string? rootRepo;
    // For approval prompts on destructive commands.
    private readonly Thread  thread;

    internal override string Name => "git";

    private GitMulti(Dictionary<string, string> repos, string? rootRepo, Thread thread)
    {
        this.repos    = repos;
        this.rootRepo = rootRepo;
        this.thread   = thread;
    }

    internal static GitMulti? Discover(string projectRoot, Thread thread)
    {
        if (!Directory.Exists(projectRoot))
            return null;

        Dictionary<string, string> repos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string? rootRepo = IsRepo(projectRoot) ? Path.GetFileName(Path.TrimEndingDirectorySeparator(projectRoot)) : null;
        if (rootRepo is not null)
            repos[rootRepo] = projectRoot;
        ScanForRepos(projectRoot, projectRoot, 1, repos);

        // A project with no repo yet still gets the tool, so she can init one and publish it.
        if (repos.Count == 0)
        {
            if (thread.Pipeline != ThreadPipeline.Code)
                return null;
            rootRepo = Path.GetFileName(Path.TrimEndingDirectorySeparator(projectRoot));
            repos[rootRepo] = projectRoot;
        }
        return new GitMulti(repos, rootRepo, thread);
    }

    private static void ScanForRepos(string dir, string projectRoot, int depth, Dictionary<string, string> repos)
    {
        IEnumerable<string> subdirs;
        try { subdirs = Directory.EnumerateDirectories(dir).ToList(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return; }

        foreach (string subdir in subdirs)
        {
            string name = Path.GetFileName(subdir);
            if (name.StartsWith('.') || skippedDirs.Contains(name))
                continue;
            if (IsRepo(subdir))
                repos[Path.GetRelativePath(projectRoot, subdir).Replace('\\', '/')] = subdir;
            else if (depth < MAX_SCAN_DEPTH)
                ScanForRepos(subdir, projectRoot, depth + 1, repos);
        }
    }

    // .git is a file in a submodule or worktree.
    private static bool IsRepo(string dir) => Path.Exists(Path.Combine(dir, ".git"));

    private string? DefaultRepo => rootRepo ?? (repos.Count == 1 ? repos.Keys.First() : null);

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "git",
            description = $"Run git against one of the project's repositories. Repos: {string.Join(", ", repos.Keys)}. Read-only commands (status, log, diff, show) are always fine. Only add, commit, push, merge, tag or branch changes when the user asked for that in this conversation; if you think one is needed, stop and ask first (\"am I good to commit this before continuing?\"). If a command is refused or blocked, stop and ask. Never get round it with another tool."
                        + (DefaultRepo is { } d ? $" (default: {d})" : "") + ". "
                        + "Works with any host (GitHub, GitLab, a company server). "
                        + "fetch before pull to preview incoming changes; diff to review before committing. "
                        + "init makes the project folder a repo. create_repo makes a new GitHub repo from args 'Owner/Name' (add 'public' to make it public; private otherwise), using the connected GitHub account, and sets it as origin; then push with args '-u origin main'. "
                        + "commit stages everything first if nothing is staged yet. Commit message: first line "
                        + "= what changed, then a blank line, then why. One commit per logical change.",
            parameters = new
            {
                type       = "object",
                properties = new
                {
                    repo = new
                    {
                        type        = "string",
                        @enum       = repos.Keys.Order().ToArray(),
                        description = "Which repository to target. Optional when there's a default."
                    },
                    command = new
                    {
                        type        = "string",
                        @enum       = new[] { "status", "fetch", "pull", "log", "diff", "add", "commit", "push", "branch", "checkout", "stash", "restore", "init", "create_repo" },
                        description = "git subcommand to run."
                    },
                    message = new
                    {
                        type        = "string",
                        description = "Commit message — required for commit. First line = what changed; blank line; then why."
                    },
                    args = new
                    {
                        type        = "string",
                        description = "Optional extra arguments (e.g. a file path for add/diff/log, a branch name for checkout, 'origin main' for push). Quote paths with spaces. add with no args stages everything; log with no args shows the last 15 commits in one line each."
                    }
                },
                required = new[] { "command" }
            }
        }
    };

    internal override Func<string, string>? Display => argsJson =>
    {
        JsonElement a = Parse(argsJson);
        string label = $"{Str(a, "command")} {Str(a, "args")}".Replace("\r", " ").Replace("\n", " ").Trim();
        if (label.Length > MAX_LABEL_CHARS)
            label = $"{label[..MAX_LABEL_CHARS]}…";
        // The marker grammar uses : > | and -- as delimiters.
        return $"<!--ari-tool-start:git:{label.Replace("--", "&#45;&#45;").Replace(":", "∶").Replace(">", "&gt;").Replace("|", "¦")}-->";
    };

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        JsonElement a = Parse(argsJson);
        string repo    = Str(a, "repo");
        string command = Str(a, "command");
        string extra   = Str(a, "args");

        if (repo.Length == 0)
            repo = DefaultRepo ?? "";
        if (!repos.TryGetValue(repo, out string? repoPath))
            return $"Unknown repo '{repo}'. Available: {string.Join(", ", repos.Keys)}";

        if (command == "init")
            return IsRepo(repoPath) ? "Already a git repository." : AriGit.Run(repoPath, ["init", "-b", "main"]) is (0, _, _) ? "Initialised an empty repository on branch main." : "git init failed.";
        if (!IsRepo(repoPath))
            return "This folder isn't a git repository yet. Run init first.";
        if (command == "create_repo")
            return await CreateRepo(repoPath, extra);
        if (command == "commit")
            return Commit(repoPath, Str(a, "message"), extra);

        string[] extraArgs = CommandSafety.Split(extra);
        if (CommandSafety.GitApprovalReason(command, extraArgs) is { } reason)
        {
            string shown = $"git {command} {extra}".Trim();
            if (!await ToolApprovals.RequestAsync(thread, $"ARI wants to run a git command in {repo} that {reason}.", shown))
                return $"Not run: this {reason}, and the user didn't approve it. If it's still needed, tell them the exact command so they can run it: {shown}";
        }

        List<string> args = new List<string> { command };
        if (command == "log" && string.IsNullOrWhiteSpace(extra))
            args.AddRange(["-n15", "--oneline"]);
        else if (command == "add" && string.IsNullOrWhiteSpace(extra))
            // Stages everything when no path is given.
            args.Add("-A");
        else if (!string.IsNullOrWhiteSpace(extra))
            args.AddRange(extraArgs);

        // AriGit.Run adds GitHub auth.
        (int code, string outp, string err) = AriGit.Run(repoPath, args.ToArray());

        string combined = (outp + "\n" + err).Trim();
        if (string.IsNullOrWhiteSpace(combined))
            combined = command switch
            {
                "status" => "Working tree clean.",
                "fetch"  => "Already up to date.",
                "pull"   => "Already up to date.",
                "add"    => "Staged.",
                "push"   => "Pushed (nothing further to report).",
                _        => "(no output)"
            };

        return code != 0 ? $"git {command} exited {code}:\n{combined}" : combined;
    }

    /// ##########################
    ///     Helpers
    /// ##########################
    // A deliberate partial stage is respected.
    private static string Commit(string repoPath, string message, string extra)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "commit needs a 'message'.";

        (int stagedCode, string _, string _) = AriGit.Run(repoPath, ["diff", "--cached", "--quiet"]);
        if (stagedCode == 0)
            AriGit.Run(repoPath, ["add", "-A"]);
        (int anyStaged, string _, string _) = AriGit.Run(repoPath, ["diff", "--cached", "--quiet"]);
        bool amending = extra.Contains("--amend", StringComparison.Ordinal);
        if (anyStaged == 0 && !amending)
            return "Nothing to commit — working tree clean.";

        (int code, string outp, string err) = AriGit.Commit(repoPath, message, CommandSafety.Split(extra));
        if (code != 0)
            return $"git commit exited {code}:\n{(outp + "\n" + err).Trim()}";

        (int _, string head, string _) = AriGit.Run(repoPath, ["log", "-1", "--format=%h %s"]);
        return $"Committed {head}";
    }


    // Making a repo on GitHub is visible to others, so it always asks the owner.
    private async Task<string> CreateRepo(string repoPath, string extra)
    {
        string[] parts = CommandSafety.Split(extra);
        string full = parts.FirstOrDefault(p => p.Contains('/')) ?? "";
        string[] ownerName = full.Split('/', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ownerName.Length != 2 || !ownerName.All(IsGitHubName))
            return "create_repo needs args 'Owner/Name', e.g. 'MyOrg/my-project'.";
        if (Common.GitHubStore.ResolveToken() is not { Length: > 0 } token)
            return "No GitHub account is connected. Ask the owner to connect one on the GitHub page in settings.";
        bool isPublic = parts.Contains("public", StringComparer.OrdinalIgnoreCase);
        string shown = $"{ownerName[0]}/{ownerName[1]} ({(isPublic ? "public" : "private")})";
        if (!await ToolApprovals.RequestAsync(thread, "ARI wants to create a new GitHub repository.", shown))
            return "Not created: the owner didn't approve it. Ask them what they'd like instead.";

        bool ownAccount = string.Equals(ownerName[0], Common.GitHubStore.Get().Login, StringComparison.OrdinalIgnoreCase);
        string url = ownAccount ? "https://api.github.com/user/repos" : $"https://api.github.com/orgs/{ownerName[0]}/repos";
        using HttpClient http = new();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ARI");
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        using HttpResponseMessage res = await http.PostAsync(url, new StringContent(JsonSerializer.Serialize(new { name = ownerName[1], @private = !isPublic }), System.Text.Encoding.UTF8, "application/json"));
        string body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
            return $"GitHub refused ({(int)res.StatusCode}): {(body.Length > 300 ? body[..300] : body)}";

        string remote = $"https://github.com/{ownerName[0]}/{ownerName[1]}.git";
        bool hasOrigin = AriGit.Run(repoPath, ["remote", "get-url", "origin"]) is (0, _, _);
        AriGit.Run(repoPath, hasOrigin ? ["remote", "set-url", "origin", remote] : ["remote", "add", "origin", remote]);
        return $"Created {shown} at https://github.com/{ownerName[0]}/{ownerName[1]} and set it as origin. Push with args '-u origin main'.";
    }

    private static bool IsGitHubName(string s) => s.Length is > 0 and <= 100 && s.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.');

    private static JsonElement Parse(string json)
    {
        try { return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json).RootElement; }
        catch { return JsonDocument.Parse("{}").RootElement; }
    }

    private static string Str(JsonElement el, string prop, string fallback = "")
        => el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? fallback : fallback;
    /// ##########################
}
