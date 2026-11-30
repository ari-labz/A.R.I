using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ARI.Common;
using System.Text.Json;

namespace ARI.LLM;

/// <summary>Runs a process and collects what it prints, with a time limit, for the shell and code tools.</summary>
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
        else { psi.ArgumentList.Add("-lc"); psi.ArgumentList.Add(command); }   // a login shell, so PATH matches the user's terminal
        return Prepare(psi, cwd);
    }

    internal static ProcessStartInfo Prepare(ProcessStartInfo psi, string cwd)
    {
        psi.WorkingDirectory       = cwd;
        psi.UseShellExecute        = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError  = true;
        psi.RedirectStandardInput  = true;   // closed straight away, so nothing waits for input that will never come
        psi.Environment["NO_COLOR"]  = "1";
        psi.Environment["TERM"]      = "dumb";
        psi.Environment["PAGER"]     = "cat";
        psi.Environment["GIT_PAGER"] = "cat";
        return psi;
    }

    internal static async Task<Result> Run(ProcessStartInfo psi, TimeSpan timeout, CancellationToken ct)
    {
        using Process p = Process.Start(psi)!;
        StringBuilder sb = new();
        object gate = new();
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (gate) sb.AppendLine(e.Data); };
        p.ErrorDataReceived  += (_, e) => { if (e.Data is not null) lock (gate) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try { p.StandardInput.Close(); } catch { }

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        bool timedOut = false, cancelled = false;
        try { await p.WaitForExitAsync(cts.Token); p.WaitForExit(); }   // the second call lets the output events finish
        catch (OperationCanceledException)
        {
            cancelled = ct.IsCancellationRequested;
            timedOut  = !cancelled;
            try { p.Kill(entireProcessTree: true); } catch { }
        }
        string output; lock (gate) output = sb.ToString();
        return new Result(Trim(output), p.HasExited ? p.ExitCode : -1, timedOut, cancelled);
    }

    /// <summary>Keeps the start and the end of long output, where the command line and the error usually are.</summary>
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
        if (r.TimedOut)  return body + "\n[timed out and was stopped]";
        return body + $"\n[exit code {r.ExitCode}]";
    }
}

/// <summary>Whether a command needs the owner's approval before it runs. Read-only commands go straight through; every
/// other command in the line must be on the shared allowlist (see <see cref="CommandPolicy"/> and CommandAllowlistStore),
/// or the owner is asked about it in the app, one command at a time: Deny, Allow once, or Allow every time. Dangerous and
/// opaque commands ask every time. "Approve everything" skips all of it.</summary>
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

    // The shell used to keep its own allow list in shell_settings.json; its entries join the shared list once, as keys.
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
        get { MigrateOldAllowList(); return CommandAllowlistStore.Get(); }
    }

    internal static void Save(bool autoApprove, IEnumerable<string> allow)
    {
        MigrateOldAllowList();
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new { autoApprove }, new JsonSerializerOptions { WriteIndented = true }));
        CommandAllowlistStore.Set(allow.Select(x => x.Trim()).Where(CommandPolicy.StorableKey));
    }

    internal static void SetAutoApprove(bool on) => Save(on, AllowList);

    /// <summary>Null when the command may run; otherwise the message to give Ari. allowListed is false for things that
    /// aren't shell command lines (code to run, an SSH host): those are asked about as a whole, once, every time.</summary>
    internal static async Task<string?> Approve(Thread? thread, string title, string command, bool allowListed = true, string? codeKey = null)
        => (await Decide(thread, title, command, allowListed, codeKey)).Refusal;

    /// <summary>As Approve, and also whether the owner approved this exact run when asked. A run nobody looked at goes in the sandbox.</summary>
    internal static async Task<(string? Refusal, bool Asked)> Decide(Thread? thread, string title, string command, bool allowListed = true, string? codeKey = null)
    {
        bool asked = false;
        string? refusal = await DecideCore(thread, title, command, allowListed, codeKey, () => asked = true);
        return (refusal, asked);
    }

    private static async Task<string?> DecideCore(Thread? thread, string title, string command, bool allowListed, string? codeKey, Action onAsked)
    {
        if (thread is null || !thread.IsAdminChat)
            return "Only the owner, chatting in the app, can run commands.";
        if (AutoApprove)
            return null;
        const string DENIED = "The owner didn't approve this, so it was not run. Treat that as a stop sign: ask them what they'd like instead. Do not try the same thing through another tool, a different command or smaller pieces.";
        if (!allowListed)
        {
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

        // Every command in the line that isn't read-only or already allowed is asked about on its own; one denial stops
        // the whole line. "Every time" stores the command's key, never for a dangerous or opaque one.
        // A dangerous or unanalysable command is never stored for good, but the owner may allow that exact command for the rest of
        // this thread, so a job that needs it repeatedly doesn't ask every time.
        foreach (CommandSegment found in CommandPolicy.NeedingDecision(command, AllowList))
        {
            bool threadOnly = found.Tier is CommandTier.Dangerous or CommandTier.Opaque;
            string threadKey = "! " + found.Text;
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

/// <summary>The shell approval setting, for the control panel.</summary>
public static class ShellGateAccess
{
    public static bool AutoApprove => ShellGate.AutoApprove;
    public static List<string> AllowList => ShellGate.AllowList;
    public static void Save(bool autoApprove, IEnumerable<string> allow) => ShellGate.Save(autoApprove, allow);
}

/// <summary>Commands started in the background, so a server or a long job can run while Ari carries on.</summary>
internal static class ShellJobs
{
    internal sealed class Job
    {
        internal required int Id; internal required string Command; internal required DateTime Started;
        internal required Process Process; internal readonly StringBuilder Output = new();
        internal bool Running => !Process.HasExited;
        /// <summary>The conversation that started it, woken when the job finishes or prints what it was told to watch for.</summary>
        internal string? ThreadKey;
        internal string? NotifyWhen;
        internal bool Watched, Stopped;
    }

    private static readonly ConcurrentDictionary<int, Job> jobs = new();
    private static int next;

    static ShellJobs() => AppDomain.CurrentDomain.ProcessExit += (_, _) => { foreach (Job j in jobs.Values) try { if (j.Running) j.Process.Kill(entireProcessTree: true); } catch { } };

    internal static Job Start(ProcessStartInfo psi, string command, string? threadKey = null, string? notifyWhen = null)
    {
        Process p = Process.Start(psi)!;
        Job job = new() { Id = Interlocked.Increment(ref next), Command = command, Started = DateTime.Now, Process = p, ThreadKey = threadKey, NotifyWhen = string.IsNullOrWhiteSpace(notifyWhen) ? null : notifyWhen.Trim() };
        void Line(string? data)
        {
            if (data is null)
                return;
            lock (job.Output) { job.Output.AppendLine(data); if (job.Output.Length > 200_000) job.Output.Remove(0, 50_000); }
            // An output watch fires once, on the first line that contains the text.
            if (job.ThreadKey is not null && job.NotifyWhen is not null && !job.Watched && data.Contains(job.NotifyWhen, StringComparison.OrdinalIgnoreCase))
            {
                job.Watched = true;
                ParentReports.Send(job.ThreadKey, $"shell #{job.Id}", $"[Background job {job.Id} printed what you were watching for: \"{job.NotifyWhen}\"]\n{Tail(job, 1500)}");
            }
        }
        p.OutputDataReceived += (_, e) => Line(e.Data);
        p.ErrorDataReceived  += (_, e) => Line(e.Data);
        // A job that ends by itself wakes the conversation that started it; one she stopped on purpose doesn't.
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) =>
        {
            if (job.ThreadKey is null || job.Stopped)
                return;
            System.Threading.Thread.Sleep(300);   // let the last lines of output arrive
            ParentReports.Send(job.ThreadKey, $"shell #{job.Id}", $"[Background job {job.Id} finished (exit {job.Process.ExitCode}): {(job.Command.Length > 80 ? job.Command[..80] + "…" : job.Command)}]\n{Tail(job, 3000)}");
        };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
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
        string text; lock (j.Output) text = j.Output.ToString().TrimEnd();
        return text.Length <= chars ? (text.Length == 0 ? "(no output yet)" : text) : "…" + text[^chars..];
    }
}
