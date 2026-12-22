using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ARI.Common;
using System.Text.Json;

namespace ARI.LLM;

internal static class ProcessRunner
{
    private const int MAX_CHARS = 40_000;

    internal sealed record Result(string Output, int ExitCode, bool TimedOut, bool Cancelled);

    internal static ProcessStartInfo ShellInfo(string command, string cwd)
    {
        ProcessStartInfo psi = OperatingSystem.IsWindows() ? new("cmd.exe") : new("/bin/bash");
        if (OperatingSystem.IsWindows())
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        // A login shell, so PATH matches the user's terminal
        else
        {
            psi.ArgumentList.Add("-lc");
            psi.ArgumentList.Add(command);
        }
        return Prepare(psi, cwd);
    }

    private static readonly string[] toolchainDirs = { ".dotnet", ".dotnet/tools", ".local/bin", ".cargo/bin", ".bun/bin", "go/bin", ".deno/bin", ".volta/bin" };

    // A program started directly (not through a shell) is looked up in her toolchain folders first.
    internal static string Find(string program)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (string rel in toolchainDirs)
        {
            string candidate = Path.Combine(home, rel, program);
            if (File.Exists(candidate))
                return candidate;
        }
        return program;
    }

    // Tools she installs into her user folder work on the next command, without editing any shell profile.
    private static void AddToolchains(ProcessStartInfo psi)
    {
        if (OperatingSystem.IsWindows())
            return;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        List<string> found = new();
        foreach (string rel in toolchainDirs)
        {
            string dir = Path.Combine(home, rel);
            if (Directory.Exists(dir))
                found.Add(dir);
        }
        if (Directory.Exists("/opt/homebrew/bin"))
            found.Add("/opt/homebrew/bin");
        string current = psi.Environment.TryGetValue("PATH", out string? path) ? path ?? "" : "";
        psi.Environment["PATH"] = string.Join(':', found.Append(current));
        if (Directory.Exists(Path.Combine(home, ".dotnet")))
            psi.Environment["DOTNET_ROOT"] = Path.Combine(home, ".dotnet");
    }

    internal static ProcessStartInfo Prepare(ProcessStartInfo psi, string cwd)
    {
        psi.WorkingDirectory       = cwd;
        psi.UseShellExecute        = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError  = true;
        // Closed straight away, so nothing waits for input that will never come.
        psi.RedirectStandardInput  = true;
        // A compiler or build server left running keeps the sandbox of the project that started it, so the next project's build is refused.
        psi.Environment["UseSharedCompilation"]    = "false";
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        psi.Environment["NO_COLOR"]  = "1";
        AddToolchains(psi);
        psi.Environment["TERM"]      = "dumb";
        psi.Environment["PAGER"]     = "cat";
        psi.Environment["GIT_PAGER"] = "cat";
        return psi;
    }

    // A line starting with this, from a program run with a bridge, is a request the bridge answers on its stdin.
    internal const string BRIDGE_MARK = "\u001eARI_CALL ";

    internal static async Task<Result> Run(ProcessStartInfo psi, TimeSpan timeout, CancellationToken ct, Func<string, Task<string>>? bridge = null)
    {
        using Process p = OwnProcess.Start(psi);
        StringBuilder sb = new();
        object gate = new();
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            if (bridge is not null && e.Data.StartsWith(BRIDGE_MARK, StringComparison.Ordinal))
            {
                string request = e.Data[BRIDGE_MARK.Length..];
                // The program waits for this answer, so requests arrive one at a time.
                _ = Task.Run(async () =>
                {
                    string reply;
                    try { reply = await bridge(request); }
                    catch (Exception ex) { reply = System.Text.Json.JsonSerializer.Serialize(new { error = ex.Message }); }
                    try { await p.StandardInput.WriteLineAsync(reply); await p.StandardInput.FlushAsync(); } catch { }
                });
                return;
            }
            lock (gate) sb.AppendLine(e.Data);
        };
        p.ErrorDataReceived  += (_, e) => { if (e.Data is not null) lock (gate) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (bridge is null)
            try { p.StandardInput.Close(); } catch { }

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        bool timedOut = false, cancelled = false;
        // The second call lets the output events finish
        try
        {
            await p.WaitForExitAsync(cts.Token);
            p.WaitForExit();
        }
        catch (OperationCanceledException)
        {
            cancelled = ct.IsCancellationRequested;
            timedOut  = !cancelled;
            OwnProcess.Stop(p);
        }
        string output;
        lock (gate)
            output = sb.ToString();
        return new Result(Trim(output), p.HasExited ? p.ExitCode : -1, timedOut, cancelled);
    }

    // The command line and the result are usually at the start and end.
    internal static string Trim(string text)
    {
        text = text.TrimEnd();
        if (text.Length <= MAX_CHARS)
            return text;
        return text[..12_000] + $"\n… [{text.Length - 38_000:N0} characters omitted] …\n" + text[^26_000..];
    }

    internal static string Format(Result r)
    {
        string body = r.Output.Length == 0 ? "(no output)" : r.Output;
        if (r.Cancelled)
            return body + "\n[stopped]";
        if (r.TimedOut)
            return body + "\n[timed out and was stopped]";
        return body + $"\n[exit code {r.ExitCode}]";
    }
}

internal static class ShellGate
{
    private static string SettingsFile => Path.Combine(Paths.PersistentData, "shell_settings.json");
    private static readonly object migrateLock = new();
    private static bool migrated;

    private static bool ReadAutoApprove()
    {
        try
        {
            if (!File.Exists(SettingsFile))
                return false;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(SettingsFile));
            return doc.RootElement.TryGetProperty("autoApprove", out JsonElement v) && v.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    // Its entries are migrated from the old shell_settings.json.
    private static void MigrateOldAllowList()
    {
        lock (migrateLock)
        {
            if (migrated)
                return;
            migrated = true;
            try
            {
                if (!File.Exists(SettingsFile))
                    return;
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(SettingsFile));
                if (!doc.RootElement.TryGetProperty("allow", out JsonElement a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() == 0)
                    return;
                List<string> keys = a.EnumerateArray()
                    .Select(e => CommandPolicy.Analyze(e.GetString() ?? "").FirstOrDefault())
                    .Where(seg => seg is { Tier: CommandTier.Allowable, Key: { } k } && CommandPolicy.StorableKey(k))
                    .Select(seg => seg!.Key!).ToList();
                CommandAllowlistStore.Set(CommandAllowlistStore.Get().Concat(keys));
                File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new { autoApprove = ReadAutoApprove() }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* keep the old file as it is */ }
        }
    }

    internal static bool AutoApprove => ReadAutoApprove();

    internal static List<string> AllowList
    {
        get
        {
            MigrateOldAllowList();
            return CommandAllowlistStore.Get();
        }
    }

    internal static void Save(bool autoApprove, IEnumerable<string> allow)
    {
        MigrateOldAllowList();
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new { autoApprove }, new JsonSerializerOptions { WriteIndented = true }));
        CommandAllowlistStore.Set(allow.Select(x => x.Trim()).Where(CommandPolicy.StorableKey));
    }

    internal static void SetAutoApprove(bool on) => Save(on, AllowList);

    internal static async Task<string?> Approve(Thread? thread, string title, string command, bool allowListed = true, string? codeKey = null)
        => (await Decide(thread, title, command, allowListed, codeKey)).Refusal;

    internal static async Task<(string? Refusal, bool Asked)> Decide(Thread? thread, string title, string command, bool allowListed = true, string? codeKey = null, bool sandboxed = false)
    {
        bool asked = false;
        string? refusal = await DecideCore(thread, title, command, allowListed, codeKey, sandboxed, () => asked = true);
        return (refusal, asked);
    }

    private static async Task<string?> DecideCore(Thread? thread, string title, string command, bool allowListed, string? codeKey, bool sandboxed, Action onAsked)
    {
        if (thread is null || !thread.IsAdminChat)
            return "Only the owner, chatting in the app, can run commands.";
        if (AutoApprove)
            return null;
        const string DENIED = "The owner didn't approve this, so it was not run. Treat that as a stop sign: ask them what they'd like instead. Do not try the same thing through another tool, a different command or smaller pieces.";
        // Once the owner has approved a build plan, the work it needs (installing SDKs and packages, building, running
        // scripts) runs without asking when it runs inside the sandbox. Only privilege, disk and machine-level commands still ask.
        bool building = sandboxed && thread.Pipeline == ThreadPipeline.Code && thread.Phase == CodePhase.Development && thread.PlanApproved;
        if (!allowListed)
        {
            if (building)
                return null;
            if (codeKey is not null)
            {
                if (ThreadCommandAllowlist.Contains(thread.Key, codeKey))
                    return null;
                CommandSegment segment = new(command, codeKey, CommandTier.Allowable, null, ThreadScoped: true);
                ApprovalDecision decision = await ToolApprovals.DecideAsync(thread, title, command, segment);
                if (decision == ApprovalDecision.Deny)
                    return DENIED;
                onAsked();
                if (decision == ApprovalDecision.Always)
                    ThreadCommandAllowlist.Add(thread.Key, codeKey);
                return null;
            }
            if (await ToolApprovals.DecideAsync(thread, title, command) == ApprovalDecision.Deny)
                return DENIED;
            onAsked();
            return null;
        }

        foreach (CommandSegment found in CommandPolicy.NeedingDecision(command, AllowList))
        {
            if (building && (found.Tier == CommandTier.Allowable || found.Reason == CommandPolicy.SHELL_CODE))
                continue;
            bool threadOnly = found.Tier is CommandTier.Dangerous or CommandTier.Opaque;
            // Opaque commands can't be summarised safely, so those are remembered word for word.
            string threadKey = "! " + (found.Tier == CommandTier.Dangerous ? CommandPolicy.DangerShape(found.Text) : found.Text);
            if (threadOnly && ThreadCommandAllowlist.Contains(thread.Key, threadKey))
                continue;
            CommandSegment segment = threadOnly ? found with { ThreadScoped = true } : found;
            ApprovalDecision decision = await ToolApprovals.DecideAsync(thread, title, command, segment);
            if (decision == ApprovalDecision.Deny)
                return DENIED;
            onAsked();
            if (decision != ApprovalDecision.Always)
                continue;
            if (threadOnly)
                ThreadCommandAllowlist.Add(thread.Key, threadKey);
            else if (segment is { Tier: CommandTier.Allowable, Key: { } key } && CommandPolicy.StorableKey(key))
                CommandAllowlistStore.Add(key);
        }
        return null;
    }
}

public static class ShellGateAccess
{
    public static bool AutoApprove => ShellGate.AutoApprove;
    public static List<string> AllowList => ShellGate.AllowList;
    public static void Save(bool autoApprove, IEnumerable<string> allow) => ShellGate.Save(autoApprove, allow);
}

// So a server or a long job can run while she carries on.
internal static class ShellJobs
{
    internal sealed class Job
    {
        internal required int Id;
        internal required string Command;
        internal required DateTime Started;
        internal required Process Process;
        internal readonly StringBuilder Output = new();
        internal bool Running => !Process.HasExited;
        internal string? ThreadKey;
        internal string? NotifyWhen;
        internal bool Watched, Stopped;
    }

    private static readonly ConcurrentDictionary<int, Job> jobs = new();
    private static int next;

    static ShellJobs() => AppDomain.CurrentDomain.ProcessExit += (_, _) => { foreach (Job j in jobs.Values) OwnProcess.Stop(j.Process); };

    internal static Job Start(ProcessStartInfo psi, string command, string? threadKey = null, string? notifyWhen = null)
    {
        Process p = OwnProcess.Start(psi);
        Job job = new() { Id = Interlocked.Increment(ref next), Command = command, Started = DateTime.Now, Process = p, ThreadKey = threadKey, NotifyWhen = string.IsNullOrWhiteSpace(notifyWhen) ? null : notifyWhen.Trim() };
        void Line(string? data)
        {
            if (data is null)
                return;
            lock (job.Output)
            {
                job.Output.AppendLine(data);
                if (job.Output.Length > 200_000)
                    job.Output.Remove(0, 50_000);
            }
            // Fires once, on the first line that contains the text.
            if (job.ThreadKey is not null && job.NotifyWhen is not null && !job.Watched && data.Contains(job.NotifyWhen, StringComparison.OrdinalIgnoreCase))
            {
                job.Watched = true;
                ParentReports.Send(job.ThreadKey, $"shell #{job.Id}", $"[Background job {job.Id} printed what you were watching for: \"{job.NotifyWhen}\"]\n{Tail(job, 1500)}");
            }
        }
        p.OutputDataReceived += (_, e) => Line(e.Data);
        p.ErrorDataReceived  += (_, e) => Line(e.Data);
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) =>
        {
            if (job.ThreadKey is null || job.Stopped)
                return;
            // Lets the last lines of output arrive.
            System.Threading.Thread.Sleep(300);
            ParentReports.Send(job.ThreadKey, $"shell #{job.Id}", $"[Background job {job.Id} finished (exit {job.Process.ExitCode}): {(job.Command.Length > 80 ? job.Command[..80] + "…" : job.Command)}]\n{Tail(job, 3000)}");
        };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try { p.StandardInput.Close(); } catch { }
        jobs[job.Id] = job;
        return job;
    }

    internal static Job? Get(int id) => jobs.TryGetValue(id, out Job? j) ? j : null;
    internal static IEnumerable<Job> All => jobs.Values.OrderBy(j => j.Id);

    internal static string Describe(Job j) =>
        $"job {j.Id}: {(j.Running ? "running" : $"finished (exit {j.Process.ExitCode})")} · started {j.Started:HH:mm:ss} · {(j.Command.Length > 80 ? j.Command[..80] + "…" : j.Command)}";

    internal static string Tail(Job j, int chars = 8000)
    {
        string text;
        lock (j.Output)
            text = j.Output.ToString().TrimEnd();
        return text.Length <= chars ? (text.Length == 0 ? "(no output yet)" : text) : "…" + text[^chars..];
    }
}
