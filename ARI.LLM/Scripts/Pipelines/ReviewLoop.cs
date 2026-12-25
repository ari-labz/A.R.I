using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

public sealed class PathwayTool
{
    public string       Name        { get; set; } = "";
    public List<string> Args { get; set; } = new();
    public string       Description { get; set; } = "";

    internal string Signature => $"{Name}({string.Join(", ", Args)})";
}

internal sealed class ReviewLoop
{
    internal static readonly AsyncLocal<ReviewLoop?> Active = new();

    internal required Thread Chat;
    internal required CustomAgent Reviewer;
    internal required Agent Writer;
    internal required string ReviewerReplyPort;
    // Its other inputs, read when it runs.
    internal required Func<Dictionary<string, string>> ReviewerInputs;
    internal required string Message;
    // The pathway wired back to the writer, such as Fail.
    internal string?              LoopPathway;
    internal string               CritiquePort = "critique";
    internal int MaxRounds = 2;
    internal DateTime UserSentAt = DateTime.Now;
    internal List<Step> Steps = new();
    internal Stopwatch Total = Stopwatch.StartNew();

    internal enum StepKind { None, Write, Pass, Fail, Settle, End }

    internal sealed record Step(string Who, string What, double Seconds, StepKind Kind = StepKind.None);

    private static readonly PathwayTool Settle = new() { Name = "Settle", Description = "You are out of attempts. End the turn and keep the reply as it now is." };

    internal async Task Run(Func<string> currentReply, Func<List<ReplyEdit>, Task> apply, Action<string> appendMarker, CancellationToken ct)
    {
        List<PathwayTool> all = Reviewer.Pathways ?? new();
        // The time since setup is how long the writer took.
        int w = Steps.FindIndex(st => st.Kind == StepKind.Write);
        if (w >= 0)
            Steps[w] = Steps[w] with { What = $"wrote the reply ({Words(currentReply())} words)", Seconds = Total.Elapsed.TotalSeconds };
        List<string> log = new();
        int fails = 0;
        for (int attempt = 1; attempt <= MaxRounds + 2 && !ct.IsCancellationRequested; attempt++)
        {
            bool outOfRounds = fails >= MaxRounds;
            List<PathwayTool> offered = outOfRounds && LoopPathway is not null
                ? all.Where(p => !p.Name.Equals(LoopPathway, StringComparison.OrdinalIgnoreCase)).Append(Settle).ToList()
                : all;
            string reply = currentReply();
            Stopwatch sw = Stopwatch.StartNew();
            (string name, Dictionary<string, string> args) = await Ask(reply, attempt, outOfRounds, offered, log, ct);
            string reason = args.GetValueOrDefault("reason") ?? args.Values.FirstOrDefault() ?? "";
            bool loops = LoopPathway is not null && name.Equals(LoopPathway, StringComparison.OrdinalIgnoreCase) && !outOfRounds;
            string call = args.Count == 0 ? $"{name}()" : $"{name}({string.Join(", ", args.Values.Select(v => $"\"{Short(v)}\""))})";
            Steps.Add(new Step(Reviewer.Name, call, sw.Elapsed.TotalSeconds, loops ? StepKind.Fail : name.Equals("Settle", StringComparison.OrdinalIgnoreCase) ? StepKind.Settle : StepKind.Pass));
            log.Add($"Attempt {attempt}: you called {call}.");
            Shared.Logger.LogInformation("[Review] ({Thread}) attempt {N}: {Call}", Chat.Key, attempt, call);
            if (!loops)
                break;

            fails++;
            Stopwatch rw = Stopwatch.StartNew();
            string revised = await Rewrite(reply, reason, ct);
            if (revised.Length == 0 || revised == reply)
            {
                Steps.Add(new Step(WriterLabel, "could not improve it", rw.Elapsed.TotalSeconds));
                continue;
            }
            await apply(ReplyDiff.Edits(reply, revised));
            if (currentReply().Trim() != revised.Trim())
                await apply(new() { new ReplyEdit(currentReply().Trim(), revised.Trim()) });
            Steps.Add(new Step(WriterLabel, $"rewrote ({Words(revised)} words) · round {fails + 1}", rw.Elapsed.TotalSeconds));
        }
        Steps.Add(new Step("END", "sent to you", Total.Elapsed.TotalSeconds, StepKind.End));
        string json = JsonSerializer.Serialize(new { steps = Steps.Select(s => new { who = s.Who, what = s.What, s = Math.Round(s.Seconds, 1), kind = s.Kind == StepKind.None ? "" : s.Kind.ToString().ToLowerInvariant() }) });
        appendMarker("\n<!--ari-review:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)) + "-->");
    }

    internal Task<(string, Dictionary<string, string>)> AskOnce(string reply, int attempt, bool outOfRounds, CancellationToken ct)
    {
        List<PathwayTool> all = Reviewer.Pathways ?? new();
        List<PathwayTool> offered = outOfRounds && LoopPathway is not null
            ? all.Where(p => !p.Name.Equals(LoopPathway, StringComparison.OrdinalIgnoreCase)).Append(Settle).ToList() : all;
        return Ask(reply, attempt, outOfRounds, offered, new List<string>(), ct);
    }

    private string WriterLabel => Writer is Dialogue ? "Dialogue" : Writer.Name;

    // The first call wins.
    private async Task<(string, Dictionary<string, string>)> Ask(string reply, int attempt, bool outOfRounds, List<PathwayTool> offered, List<string> log, CancellationToken ct)
    {
        (string Name, Dictionary<string, string> Args)? chosen = null;
        // The read-only filter would hide the pathway tools.
        Thread scratch = new(ThreadPipeline.Dialogue, $"review:{Guid.NewGuid():N}") { Internal = true };
        foreach (PathwayTool p in offered)
        {
            PathwayTool tool = p;
            object schema = new
            {
                type = "function",
                function = new
                {
                    name = tool.Name, description = tool.Description,
                    parameters = new { type = "object", properties = tool.Args.ToDictionary(a => a, a => (object)new { type = "string" }), required = tool.Args.ToArray() },
                },
            };
            scratch.RegisterTool(tool.Name, schema, argsJson =>
            {
                Dictionary<string, string> args = new(StringComparer.OrdinalIgnoreCase);
                try { foreach (JsonProperty prop in JsonDocument.Parse(argsJson).RootElement.EnumerateObject()) args[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? "" : prop.Value.ToString(); } catch { }
                chosen ??= (tool.Name, args);
                return Task.FromResult<ToolResult>("Recorded. You are done: write nothing more.");
            });
        }

        Dictionary<string, string> filled = ReviewerInputs();
        filled[ReviewerReplyPort] = reply;
        filled["message"] = Message;
        filled["attempt"] = attempt.ToString();
        filled["max_attempts"] = (MaxRounds + 1).ToString();
        filled["attempt_log"] = log.Count == 0 ? "(this is the first attempt)" : string.Join("\n", log);
        filled["seconds_since_reply"] = ((int)(DateTime.Now - UserSentAt).TotalSeconds).ToString();

        string userText = string.IsNullOrWhiteSpace(Reviewer.MessagePrompt) ? $"The reply to review:\n{reply}" : PipelineGraph.Fill(Reviewer.MessagePrompt, filled);
        StringBuilder added = new();
        added.AppendLine().AppendLine().AppendLine("— added by ARI —");
        added.AppendLine($"Attempt {attempt} of {MaxRounds + 1}. The user has been waiting {filled["seconds_since_reply"]} seconds.");
        if (log.Count > 0)
            added.AppendLine(string.Join("\n", log));
        if (outOfRounds)
            added.AppendLine("You are out of attempts: the reply can't be sent back again.");
        added.AppendLine("Finish by calling exactly one of your tools:");
        foreach (PathwayTool p in offered)
            added.AppendLine($"  {p.Signature}  {p.Description}");

        using IDisposable _ = CustomAgent.Resolve(PipelineGraph.Fill(Reviewer.AgentPrompt, filled));
        await Reviewer.Prompt(scratch, userText + added, new PromptOptions { Ct = ct, MaxTokensOverride = 800 });
        if (chosen is null)
        {
            string names = string.Join(", ", offered.Select(p => p.Signature));
            await Reviewer.Prompt(scratch, $"You didn't call a tool. Call exactly one of these now: {names}.", new PromptOptions { Ct = ct, MaxTokensOverride = 400 });
        }
        return chosen is { } c ? (c.Name, c.Args) : (offered[0].Name, new Dictionary<string, string>());
    }

    private async Task<string> Rewrite(string reply, string reason, CancellationToken ct)
    {
        Thread scratch = new(ThreadPipeline.Dialogue, $"rewrite:{Guid.NewGuid():N}") { Internal = true, ReadOnlyTools = true };
        string text = $"The user said:\n{Message}\n\nYou replied:\n{reply}\n\nA reviewer read your reply and said:\n{reason}\n\n" +
                      "Write your reply again with that fixed. Change only what the review asks for and keep everything else word for word. Output only the reply.";
        Agent.PromptTokens.Value = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [CritiquePort] = reason, ["memory"] = "", ["memories"] = "" };
        try
        {
            string result = await Writer.Prompt(scratch, text, new PromptOptions { Ct = ct, MaxTokensOverride = Math.Max(400, reply.Length) });
            return Regex.Replace(result, @"<!--ari-[^>]*-->", "").Trim();
        }
        finally { Agent.PromptTokens.Value = null; }
    }

    private static string Short(string s) => s.Length <= 80 ? s : s[..77] + "…";
    private static int Words(string s) => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}

// So the change can be shown being made.
internal static class ReplyDiff
{
    private static readonly Regex Token = new(@"\s+|[^\s]+", RegexOptions.Compiled);

    internal static List<ReplyEdit> Edits(string before, string after)
    {
        before = before.Trim();
        after = after.Trim();
        string[] a = Token.Matches(before).Select(m => m.Value).ToArray(), b = Token.Matches(after).Select(m => m.Value).ToArray();
        if (a.Length == 0 || a.Length > 1500 || b.Length > 1500)
            return new() { new ReplyEdit(before, after) };

        int[,] lcs = new int[a.Length + 1, b.Length + 1];
        for (int i = a.Length - 1; i >= 0; i--)
            for (int j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        // Mostly rewritten, so one replacement reads better.
        if (lcs[0, 0] < a.Length * 0.4)
            return new() { new ReplyEdit(before, after) };

        List<(int A0, int A1, int B0, int B1)> hunks = new();
        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y])
            {
                x++;
                y++;
                continue;
            }
            int ax = x, by = y;
            while ((x < a.Length || y < b.Length) && !(x < a.Length && y < b.Length && a[x] == b[y]))
            {
                if (y >= b.Length || (x < a.Length && lcs[x + 1, y] >= lcs[x, y + 1]))
                    x++;
                else
                    y++;
            }
            hunks.Add((ax, x, by, y));
        }

        List<ReplyEdit> edits = new();
        foreach ((int a0, int a1, int b0, int b1) in hunks)
        {
            // Until the old text appears exactly once, so the edit can't land in the wrong place.
            int l = a0, r = a1;
            string Old() => string.Concat(a[l..r]);
            for (int grow = 0; grow < 12 && (Old().Trim().Length == 0 || Count(before, Old()) != 1); grow++)
            {
                if (l > 0)
                    l--;
                if (r < a.Length && (Old().Trim().Length == 0 || Count(before, Old()) != 1))
                    r++;
            }
            string oldText = Old();
            if (oldText.Length == 0 || Count(before, oldText) != 1)
                return new() { new ReplyEdit(before, after) };
            string newText = string.Concat(a[l..a0]) + string.Concat(b[b0..b1]) + string.Concat(a[a1..r]);
            edits.Add(new ReplyEdit(oldText, newText));
        }
        return edits.Count > 6 ? new() { new ReplyEdit(before, after) } : edits;
    }

    private static int Count(string s, string part)
    {
        int n = 0, at = 0;
        while ((at = s.IndexOf(part, at, StringComparison.Ordinal)) >= 0)
        {
            n++;
            at += Math.Max(1, part.Length);
        }
        return n;
    }
}

internal static class CodeReview
{
    internal sealed record Rule(string Pattern, string Why);

    private static readonly Rule[] defaultRules =
    [
        new(@"Co-Authored-By", "attribution lines are never added to code or commits"),
        new(@"Generated with \[?Claude", "attribution lines are never added to code or commits"),
        new(@"(?i)\b(api[_-]?key|secret|password|token)\b\s*[:=]\s*[""'][A-Za-z0-9_\-\.]{16,}[""']", "a secret is written into the code"),
    ];

    internal static List<Rule> Rules()
    {
        string path = Path.Combine(Paths.PersistentData, "CodeRules.json");
        try
        {
            if (!File.Exists(path))
                File.WriteAllText(path, JsonSerializer.Serialize(defaultRules, new JsonSerializerOptions { WriteIndented = true }));
            return JsonSerializer.Deserialize<List<Rule>>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? defaultRules.ToList();
        }
        catch { return defaultRules.ToList(); }
    }

    private const int MAX_REVIEW_CHARS = 40000;

    // New files and projects with no repo have no git diff, and a reviewer shown only file names can't review anything, so their whole content is shown as added lines.
    internal static string Changes(string? root, IEnumerable<string> touched)
    {
        List<string> files = touched.Distinct().ToList();
        if (files.Count == 0)
            return "";
        StringBuilder sb = new();
        bool hasRepo = root is { Length: > 0 } && Directory.Exists(Path.Combine(root, ".git"));
        foreach (string file in files)
        {
            string diff = hasRepo ? GitDiff(root!, file) : "";
            sb.Append(diff.Length > 0 ? diff : AsAddedFile(root, file));
            if (sb.Length > MAX_REVIEW_CHARS)
                return sb.ToString(0, MAX_REVIEW_CHARS) + "\n… (changes cut short)";
        }
        return sb.ToString();
    }

    // The files are on the user's computer. Looked for here, every one of them read as deleted.
    private static async Task<string> DesktopChanges(DesktopLink? desktop, IEnumerable<string> touched)
    {
        StringBuilder sb = new();
        foreach (string file in desktop is null ? [] : touched.Distinct())
        {
            sb.Append(await desktop!.Change(file));
            if (sb.Length > MAX_REVIEW_CHARS)
                return sb.ToString(0, MAX_REVIEW_CHARS) + "\n… (changes cut short)";
        }
        return sb.ToString();
    }

    private const int MAX_CODEBASE_CHARS = 40000;
    private static readonly HashSet<string> sourceExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".ts", ".tsx", ".js", ".jsx", ".py", ".go", ".rs", ".java", ".kt", ".swift", ".cpp", ".c", ".h", ".hpp", ".rb", ".php" };
    private static readonly HashSet<string> skippedDirs = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".git", "dist", "build", "target", "__pycache__", ".venv", "venv", ".next", "coverage" };
    private static readonly Regex outlineLine = new(@"^\s*(public|internal|protected|private|export|class|interface|def|func|fn|struct|enum|abstract|sealed|static)\b.*[({]?\s*$", RegexOptions.Compiled);

    // So the reviewer judges the change against the whole design, not just the lines it touched: the rest of the source in full while it fits, then each remaining file's outline.
    internal static string Codebase(string? root, IEnumerable<string> touched)
    {
        if (root is not { Length: > 0 } || !Directory.Exists(root))
            return "(no project folder)";
        return Facts(root) + UnchangedSource(root, touched);
    }

    private const int MAX_LISTED_FILES = 200;

    // Checked by code, so the reviewer doesn't have to guess whether a file exists or a rule was broken.
    private static string Facts(string root)
    {
        List<string> files = ProjectFiles(root).Select(f => Path.GetRelativePath(root, f)).OrderBy(f => f, StringComparer.Ordinal).Take(MAX_LISTED_FILES).ToList();
        List<string> breaks = SourceFiles(root).Select(f => (Name: Path.GetRelativePath(root, f), Note: ConventionCheck.Review(f))).Where(r => r.Note is not null).Select(r => r.Name + ":" + r.Note).ToList();
        string scan = breaks.Count == 0
            ? "The automatic scan of every C# file found no `var`, no underscores in names and no strings defaulted to empty. Don't fail the change for those."
            : "The automatic scan found these convention breaks:\n" + string.Join("\n", breaks);
        return $"Every file that exists in the project now (created by a tool or a command alike):\n{string.Join("\n", files)}\n\n{scan}\n{StaticClasses(root)}\n";
    }

    private static readonly Regex staticClass = new(@"\bstatic\s+(?:partial\s+)?class\s+(\w+)", RegexOptions.Compiled);

    // Extension methods have to live in a static class, so those files are left out.
    private static string StaticClasses(string root)
    {
        List<string> found = [];
        foreach (string file in SourceFiles(root).Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            string code = File.ReadAllText(file);
            if (!code.Contains("(this ", StringComparison.Ordinal))
                found.AddRange(staticClass.Matches(code).Select(m => $"{m.Groups[1].Value} in {Path.GetRelativePath(root, file)}"));
        }
        return found.Count == 0 ? "" : $"Static classes to judge against the design rules (fine only for pure functions; state, or a switch on a type or provider, belongs on an object): {string.Join(", ", found)}.\n";
    }

    private static IEnumerable<string> ProjectFiles(string dir)
    {
        foreach (string file in Directory.EnumerateFiles(dir))
            yield return Path.GetFullPath(file);
        foreach (string sub in Directory.EnumerateDirectories(dir))
            if (!skippedDirs.Contains(Path.GetFileName(sub)))
                foreach (string file in ProjectFiles(sub))
                    yield return file;
    }

    private static string UnchangedSource(string root, IEnumerable<string> touched)
    {
        HashSet<string> changed = touched.Select(f => Path.GetFullPath(Path.IsPathRooted(f) ? f : Path.Combine(root, f))).ToHashSet(StringComparer.Ordinal);
        List<string> files = SourceFiles(root).Where(f => !changed.Contains(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
        if (files.Count == 0)
            return "(every source file is in the changes above)";
        StringBuilder sb = new();
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(root, file);
            string[] lines = File.ReadAllLines(file);
            string full = $"=== {relative}\n{string.Join("\n", lines)}\n";
            if (sb.Length + full.Length <= MAX_CODEBASE_CHARS)
                sb.Append(full);
            else
                sb.Append($"=== {relative} (outline, {lines.Length} lines)\n").AppendLine(string.Join("\n", lines.Where(l => outlineLine.IsMatch(l)).Select(l => l.TrimEnd())));
        }
        return sb.Length > MAX_CODEBASE_CHARS * 2 ? sb.ToString(0, MAX_CODEBASE_CHARS * 2) + "\n… (codebase cut short)" : sb.ToString();
    }

    internal static IEnumerable<string> SourceFiles(string dir) =>
        ProjectFiles(dir).Where(f => sourceExtensions.Contains(Path.GetExtension(f)));

    private static string GitDiff(string root, string file)
    {
        try
        {
            ProcessStartInfo psi = new("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = root };
            foreach (string a in new[] { "diff", "--no-color", "-U2", "HEAD", "--", file })
                psi.ArgumentList.Add(a);
            using Process p = Process.Start(psi)!;
            Task<string> output = p.StandardOutput.ReadToEndAsync();
            return p.WaitForExit(20000) ? output.Result.Trim().Length > 0 ? output.Result : "" : "";
        }
        catch { return ""; }
    }

    private static string AsAddedFile(string? root, string file)
    {
        string path = root is { Length: > 0 } && !Path.IsPathRooted(file) ? Path.Combine(root, file) : file;
        if (!File.Exists(path))
            return $"--- {file} (deleted or moved)\n";
        string[] lines = File.ReadAllLines(path);
        return $"+++ new file {file}\n" + string.Join("\n", lines.Select(l => "+" + l)) + "\n";
    }

    internal static string? HardRuleBroken(string diff)
    {
        string[] added = diff.Split('\n').Where(l => l.StartsWith('+') && !l.StartsWith("+++")).ToArray();
        foreach (Rule r in Rules())
            foreach (string line in added)
                try { if (Regex.IsMatch(line, r.Pattern)) return $"Hard rule: {r.Why}. Line: {line.TrimStart('+').Trim()}"; } catch { }
        return null;
    }

    // Code that works isn't the same as code that's safe, and nobody else checks what she ships.
    // Only the lines that apply to the change matter; most changes need none of them.
    internal const string SECURITY_CHECKS =
        "ALSO CHECK, where the change touches these (fail with the line and the fix):\n" +
        "- Secrets: no keys, passwords or tokens in code, front-end bundles, logs or committed .env files.\n" +
        "- Input: everything from a user, file or network is checked on the server; no SQL, shell commands or file paths built by joining raw input.\n" +
        "- Access: every route checks who is asking and only returns their own data; user ids come from the session, never the request; admin pages are protected on the server.\n" +
        "- Sign-in: passwords hashed with a slow hash, login attempts limited, tokens not kept in localStorage.\n" +
        "- Uploads: type and size limited, stored names made safe, storage not public by default.\n" +
        "- Web: rate limits on public endpoints, CORS limited to the app's own origin, no stack traces shown to users, webhook signatures verified.\n" +
        "- Comments: keep comments that explain why (a workaround, a decision); removing one is a fail. A new 'for now', 'temporary' or 'hack' comment must say what the proper fix is.\n\n";

    // A diff alone can't show what was left out, so the reviewer also sees what was promised.
    private static string PlanContext(Thread thread)
    {
        string plan = thread.HandoffPayload is { Length: > 0 } p ? $"APPROVED PLAN:\n{p}\n\n" : "";
        string list = Todo.ListFor(thread.Key) is { Length: > 0 } l ? $"HER CHECKLIST NOW:\n{l}\n\n" : "";
        if (plan.Length == 0 && list.Length == 0)
            return "";
        return plan + list + "If a step of the plan or an unticked checklist line has not been done in the changes below, Fail and say which.\n\nCHANGES:\n";
    }

    internal static async Task Run(Thread thread, string message, string report, string? root, Func<List<string>> filesThisTurn, Func<string, Task<string>> again, Func<string, CustomAgent?> agentByName, CancellationToken ct)
    {
        PipelineGraph? graph = LLMModule.CodeGraph;
        PipelineGraph.Node? coder = graph?.Nodes.FirstOrDefault(n => n.Agent?.Equals("Coder", StringComparison.OrdinalIgnoreCase) == true);
        if (graph is null || coder is null)
            return;
        PipelineGraph.Node? revNode = graph.Nodes.FirstOrDefault(n => n.Type == PipelineGraph.NodeType.Agent && graph.Edges.Any(e => e.From == coder.Id && e.To == n.Id) && agentByName(n.Agent!)?.Pathways is { Count: > 0 });
        if (revNode is null || agentByName(revNode.Agent!) is not { } reviewer)
            return;
        PipelineGraph.Edge? back = graph.Edges.FirstOrDefault(e => e.From == revNode.Id && graph.IsPathway(e) && e.To == coder.Id);
        string replyPort = graph.Edges.First(e => e.From == coder.Id && e.To == revNode.Id).Port;
        string conventions = LLMModule.ConventionsProvider?.Invoke() ?? "";

        int fails = 0, max = back?.MaxRounds ?? 2;
        for (int round = 1; round <= max + 1 && !ct.IsCancellationRequested; round++)
        {
            string changes = thread.DesktopBound ? await DesktopChanges(thread.Desktop, filesThisTurn()) : Changes(root, filesThisTurn());
            if (changes.Length == 0)
                return;
            string? hard = HardRuleBroken(changes);
            string choice;
            string reason = "";
            if (hard is not null)
            {
                choice = back?.FromPort ?? "Fail";
                reason = hard;
            }
            else
            {
                ReviewLoop ask = new()
                {
                    Chat = thread, Reviewer = reviewer, Writer = reviewer, ReviewerReplyPort = replyPort, Message = message, MaxRounds = max, LoopPathway = back?.FromPort,
                    ReviewerInputs = () => new(StringComparer.OrdinalIgnoreCase) { ["changes"] = SECURITY_CHECKS + (PlanContext(thread) is { Length: > 0 } pc ? pc : "CHANGES:\n") + changes, ["conventions"] = conventions, ["codebase"] = thread.DesktopBound ? "(the project is on the user's computer, so only the changed files are shown)" : Codebase(root, filesThisTurn()) },
                };
                (choice, Dictionary<string, string> args) = await ask.AskOnce(report, round, fails >= max, ct);
                reason = args.GetValueOrDefault("reason") ?? args.Values.FirstOrDefault() ?? "";
            }
            Shared.Logger.LogInformation("[CodeReview] ({Thread}) round {N}: {Choice} {Reason}", thread.Key, round, choice, reason);
            bool loops = back is not null && choice.Equals(back.FromPort, StringComparison.OrdinalIgnoreCase) && fails < max;
            if (!loops)
                return;
            Reflector.Record(thread.Key, ReflectMode.Work, [new ReplyEdit("code review", reason)]);
            fails++;
            report = await again($"[Code review] {reason}\nFix this in the code. If you think the review is wrong, say why instead of changing anything.");
        }
    }
}

internal sealed class CodeRuleTool : Tool
{
    private const string LEARNED_HEADING = "## Learned from corrections";

    internal override string Name => "code_rule";

    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "code_rule",
            description = "Save a coding rule the person just taught you, so the code reviewer checks every future change against it. Use it when they correct how you wrote code " +
                          "(\"never use var\", \"I prefer early returns\"). kind hard: a regular expression that must never appear in an added line, for mechanical rules only; it fails a review " +
                          "with no judgement. kind soft: a preference in plain words that the reviewer weighs. Say which rule you saved. With list, shows the current rules.",
            parameters = new
            {
                type       = "object",
                properties = new
                {
                    kind    = new { type = "string", @enum = new[] { "hard", "soft", "list" }, description = "hard, soft or list." },
                    rule    = new { type = "string", description = "For hard: the regular expression. For soft: the preference, one sentence." },
                    why     = new { type = "string", description = "For hard: what breaking it means, in a few words, e.g. \"var is never used\"." },
                },
                required = new[] { "kind" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
        string Str(string k) => doc.RootElement.TryGetProperty(k, out JsonElement v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        string kind = Str("kind").ToLowerInvariant(), rule = Str("rule"), why = Str("why");
        string conventions = LLMModule.ConventionsProvider?.Invoke() ?? "";

        if (kind == "list")
        {
            string hard = string.Join("\n", CodeReview.Rules().Select(r => $"- /{r.Pattern}/ — {r.Why}"));
            int at = conventions.IndexOf(LEARNED_HEADING, StringComparison.Ordinal);
            return Task.FromResult<ToolResult>($"Hard rules:\n{hard}\n\nSoft preferences learned from corrections:\n{(at >= 0 ? conventions[(at + LEARNED_HEADING.Length)..].Trim() : "(none yet)")}");
        }
        if (rule.Length == 0)
            return Task.FromResult<ToolResult>("[Error: give the rule.]");

        if (kind == "hard")
        {
            try { _ = new Regex(rule); } catch (ArgumentException e) { return Task.FromResult<ToolResult>($"[Error: that isn't a valid regular expression: {e.Message}]"); }
            List<CodeReview.Rule> rules = CodeReview.Rules();
            if (rules.Any(r => r.Pattern == rule))
                return Task.FromResult<ToolResult>("That hard rule is already there.");
            rules.Add(new CodeReview.Rule(rule, why.Length > 0 ? why : rule));
            File.WriteAllText(Path.Combine(Paths.PersistentData, "CodeRules.json"), JsonSerializer.Serialize(rules, new JsonSerializerOptions { WriteIndented = true }));
            return Task.FromResult<ToolResult>($"Saved hard rule /{rule}/ ({why}). Every review from now on fails an added line that matches it.");
        }
        if (kind == "soft")
        {
            if (LLMModule.ConventionsSaver is not { } save)
                return Task.FromResult<ToolResult>("[Error: the coding conventions can't be saved on this server.]");
            if (conventions.Contains(rule, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<ToolResult>("That preference is already in the conventions.");
            string updated = conventions.Contains(LEARNED_HEADING) ? conventions.TrimEnd() + $"\n- {rule}\n" : conventions.TrimEnd() + $"\n\n{LEARNED_HEADING}\n- {rule}\n";
            save(updated.TrimStart());
            return Task.FromResult<ToolResult>($"Saved to the coding conventions: {rule} The reviewer weighs it from the next change on.");
        }
        return Task.FromResult<ToolResult>("[Error: kind is hard, soft or list.]");
    }
}
