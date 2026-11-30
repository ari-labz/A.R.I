using ARI.Common;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text;

namespace ARI.LLM;

/// <summary>
/// Runs and tracks subagents for each thread. spawn_agent starts one in the background and returns at once;
/// wait_for_agent holds the parent's turn open (no generation) until its agents finish, the user interjects,
/// or the wait times out. A result nobody waited for is handed to the parent at its next step boundary, so
/// it arrives mid-turn or at the start of the next turn, whichever comes first.
/// </summary>
internal static class SubagentManager
{
    internal const int MAX_RUNNING_PER_THREAD = 2;
    internal const int DEFAULT_WAIT_SECONDS = 300;
    internal const int MAX_WAIT_SECONDS = 600;
    internal static readonly TimeSpan MaxRunTime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan waitPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>The agent that runs subagent tasks. Null when not configured, which hides the tools.</summary>
    internal static Subagent? Agent { get; set; }

    /// <summary>Builds a subagent bound to a named server and optional slot ("Utility Server" or "Main Server/Subagents"), so a task can be
    /// sent to a model that is free. Returns null and the places that exist when the name doesn't match.</summary>
    internal static Func<string?, string?, (Subagent? Agent, string Places)>? AgentOn { get; set; }

    /// <summary>The servers a subagent can be sent to, each with the model it runs, as one line for the tool description.</summary>
    internal static Func<string>? ServerList { get; set; }

    // Tools a subagent may never get, whatever the parent has: control flow that belongs to the parent's own
    // turn, and anything that could widen its toolset (request_tools would let it load groups its parent
    // never had, sidestepping the subset rule).
    private static readonly HashSet<string> neverInherited = new(StringComparer.Ordinal)
    {
        "spawn_agent", "wait_for_agent", "cancel_agent", "list_tools", "request_tools", "tool_search",
        "plan_proposed", "start_build", "replan", "wake",
    };

    // Given when spawn_agent names no tools: look, don't touch. Plus any web search tool a plugin provides (see DefaultToolsNow).
    private static readonly string[] defaultTools =
    {
        "read_file", "preview_file", "list_directory", "search_files", "find_files",
        "fetch_page", "search_brain", "recall_memory", "get_time",
    };

    private static string[] DefaultToolsNow => defaultTools.Concat(WebRoles.SearchTools()).ToArray();

    internal sealed class Run
    {
        internal required int Id;
        internal required string Title;
        internal required Task<string> Task;
        internal required CancellationTokenSource Cts;
        internal required DateTime Started;
        internal bool Delivered;
        internal bool Cancelled;
        internal string?                          Worktree;   // isolated: its own git worktree, until merged or discarded
        internal string? Branch;

        internal bool Finished => Task.IsCompleted;

        internal string Report()
        {
            string name = $"Agent {Id} \"{Title}\"";
            if (!Task.IsCompleted) return $"{name} is still running.";
            if (Cancelled)         return $"{name} was cancelled.";
            if (Task.IsFaulted || Task.IsCanceled)
                return $"{name} failed: {(Task.IsCanceled ? $"ran past its {MaxRunTime.TotalMinutes:0}-minute limit" : Task.Exception?.GetBaseException().Message)}";
            return $"{name} finished:\n{Task.Result.Trim()}" + (Worktree is not null ? $"\n\nIt worked in its own copy of the project (branch {Branch}). Use merge_agent_work to bring its changes in (the owner approves), or discard_agent_work." : "");
        }
    }

    private sealed class ThreadRuns
    {
        internal readonly List<Run> Runs = new();
        internal int NextId = 1;
    }

    private static readonly ConcurrentDictionary<string, ThreadRuns> byThread = new();

    /// <summary>How many subagents this conversation has ever started (a woken turn that starts none isn't a loop).</summary>
    internal static int StartedCount(string threadKey) => byThread.TryGetValue(threadKey, out ThreadRuns? s) ? s.NextId : 0;

    /// <summary>Subagents are offered to conversations, not to internal threads (no nesting) or Discord
    /// server channels (anyone there could direct them).</summary>
    internal static bool AvailableFor(Thread t) =>
        Agent is not null && !t.Internal && !t.IsSharedChannel;

    /// <summary>Starts a subagent on its own internal thread with a title, a task prompt and optional context (it
    /// starts with a blank memory, so context carries whatever it needs from this conversation). Returns the run,
    /// or an error message.</summary>
    internal static Run? Find(Thread parent, int id)
    {
        if (!byThread.TryGetValue(parent.Key, out ThreadRuns? state))
            return null;
        lock (state) return state.Runs.FirstOrDefault(r => r.Id == id);
    }

    internal static (Run? Run, string Message) Spawn(Thread parent, string title, string task, string? context, IReadOnlyList<string>? toolNames, string? where = null, string? instructions = null, bool isolated = false)
    {
        if (Agent is not { } agent) return (null, "Subagents aren't configured on this server.");
        if (!string.IsNullOrWhiteSpace(where) || !string.IsNullOrWhiteSpace(instructions))
        {
            if (AgentOn?.Invoke(where?.Trim(), instructions?.Trim()) is not ({ } placed, _))
                return (null, $"There's no server called \"{where}\". Servers: {AgentOn?.Invoke("", null).Places}.");
            agent = placed;
        }
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(task))
            return (null, "Give the subagent a title and a prompt.");

        ThreadRuns state = byThread.GetOrAdd(parent.Key, _ => new ThreadRuns());
        int id;
        lock (state)
        {
            int running = state.Runs.Count(r => !r.Finished);
            if (running >= MAX_RUNNING_PER_THREAD)
                return (null, $"{running} agents are already running here (limit {MAX_RUNNING_PER_THREAD}). Wait for one, or cancel one.");
            id = state.NextId++;
        }

        Thread child = new Thread(ThreadPipeline.Dialogue, $"subagent:{parent.Key}:{id}") { Internal = true };
        string? worktree = null, branch = null;
        List<string> given, refused;
        if (isolated)
        {
            if (parent.FilesystemRoot is not { } root) return (null, "isolated needs a project bound to this conversation.");
            (worktree, branch, string? error) = AgentWorktrees.Create(root, parent.Key, id).GetAwaiter().GetResult();
            if (error is not null)
                return (null, error);
            child.FilesystemRoot = worktree;
            (given, refused) = InheritTools(parent, child, toolNames, rebuildIn: child);
        }
        else (given, refused) = InheritTools(parent, child, toolNames);

        CancellationTokenSource cts = new(MaxRunTime);
        Run run = new()
        {
            Id      = id,
            Title   = title,
            Cts     = cts,
            Started = DateTime.Now,
            Task    = Task.Run(async () =>
            {
                string report = await agent.RunTask(child, title, task, context, cts.Token);
                return worktree is null ? report : report + "\n\n" + await AgentWorktrees.Summarise(worktree, branch!);
            }),
            Worktree = worktree,
            Branch   = branch,
        };
        lock (state) state.Runs.Add(run);
        // A result nobody is waiting for wakes the parent if it's idle by then.
        run.Task.ContinueWith(_ => ParentReports.Nudge?.Invoke(parent.Key), TaskScheduler.Default);

        Shared.Logger.LogInformation("[Subagents] ({Thread}) started agent {Id} \"{Title}\" with [{Tools}]: {Task}",
            parent.Key, id, title, string.Join(", ", given), task);

        StringBuilder msg = new($"Agent {id} \"{title}\" started on {agent.ServerName}{(agent.Floating ? "" : "/" + agent.SlotName)}{(string.IsNullOrWhiteSpace(instructions) ? "" : " with your instructions")} with tools: {(given.Count > 0 ? string.Join(", ", given) : "none")}.");
        if (refused.Count > 0)
            msg.Append($" Not given (not loaded in this conversation, or never available to subagents): {string.Join(", ", refused)}.");
        msg.Append(" Call wait_for_agent when you need its result.");
        return (run, msg.ToString());
    }

    /// <summary>Copies the allowed tools from the parent's live tool table onto the child. A subagent can never
    /// hold a tool its parent doesn't currently have.</summary>
    private static (List<string> Given, List<string> Refused) InheritTools(Thread parent, Thread child, IReadOnlyList<string>? requested, Thread? rebuildIn = null)
    {
        bool explicitList = requested is { Count: > 0 };
        IEnumerable<string> wanted = explicitList ? requested! : DefaultToolsNow;
        List<string> given = new(), refused = new();
        foreach (string name in wanted.Distinct(StringComparer.Ordinal))
        {
            if (rebuildIn is not null && AgentWorktrees.NotInWorktree.Contains(name))
            {
                refused.Add(name + " (runs in the main folder, not the agent's copy)");
                continue;
            }
            if (rebuildIn is not null && AgentWorktrees.Rebuilt.Contains(name) && !neverInherited.Contains(name))
            {
                if (ToolFactories.TryBuild(name, rebuildIn, out Tool built))
                {
                    built.Register(child);
                    given.Add(name);
                }
                else if (explicitList)
                    refused.Add(name);
                continue;
            }
            if (!neverInherited.Contains(name) && parent.tools.TryGetValue(name, out (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) entry))
            {
                child.tools[name] = entry;
                given.Add(name);
            }
            // defaults the parent lacks are skipped quietly
            else if (explicitList)
                refused.Add(name);
        }
        return (given, refused);
    }

    /// <summary>The holding pattern. Returns when every listed agent has finished, the user interjects, the
    /// wait times out, or the parent turn is cancelled. Reports each agent's state either way.</summary>
    internal static async Task<string> Wait(Thread parent, IReadOnlyList<int>? ids, int maxSeconds, CancellationToken ct)
    {
        if (!byThread.TryGetValue(parent.Key, out ThreadRuns? state))
            return "No agents have been started here.";
        List<Run> targets;
        lock (state)
            targets = ids is { Count: > 0 }
                ? state.Runs.Where(r => ids.Contains(r.Id)).ToList()
                : state.Runs.Where(r => !r.Delivered).ToList();
        if (targets.Count == 0)
            return "No matching agents to wait for.";

        int seconds = maxSeconds <= 0 ? DEFAULT_WAIT_SECONDS : Math.Min(maxSeconds, MAX_WAIT_SECONDS);
        DateTime until = DateTime.Now.AddSeconds(seconds);
        string? stoppedBecause = null;
        Task all = Task.WhenAll(targets.Select(r => (Task)r.Task));

        while (!all.IsCompleted)
        {
            if (parent.HasInterjections)
            {
                stoppedBecause = "The user sent a message while you were waiting. Read it; you can wait again afterwards.";
                break;
            }
            if (ParentReports.HasAny(parent.Key))
            {
                stoppedBecause = "A conversation you opened reported back while you were waiting. Read it; you can wait again afterwards.";
                break;
            }
            if (DateTime.Now >= until)   { stoppedBecause = $"Stopped waiting after {seconds}s. Wait again, or carry on and the results will reach you when they're ready."; break; }
            if (ct.IsCancellationRequested)
            {
                stoppedBecause = "Your turn was stopped.";
                break;
            }
            try { await Task.WhenAny(all, Task.Delay(waitPoll, ct)); }
            catch (OperationCanceledException) { }
        }

        StringBuilder sb = new();
        if (stoppedBecause is not null)
            sb.AppendLine(stoppedBecause).AppendLine();
        lock (state)
        {
            foreach (Run r in targets)
            {
                sb.AppendLine(r.Report()).AppendLine();
                if (r.Finished)
                    r.Delivered = true;
            }
            Prune(state);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Titles of the agents a wait with these ids would cover (all undelivered when ids is empty).</summary>
    internal static List<string> Titles(Thread parent, IReadOnlyList<int>? ids)
    {
        if (!byThread.TryGetValue(parent.Key, out ThreadRuns? state))
            return new();
        lock (state)
            return (ids is { Count: > 0 } ? state.Runs.Where(r => ids.Contains(r.Id)) : state.Runs.Where(r => !r.Delivered))
                .Select(r => r.Title).ToList();
    }

    internal static string Cancel(Thread parent, int id)
    {
        if (!byThread.TryGetValue(parent.Key, out ThreadRuns? state)) return $"No agent {id} here.";
        lock (state)
        {
            Run? r = state.Runs.FirstOrDefault(x => x.Id == id);
            if (r is null)   return $"No agent {id} here.";
            if (r.Finished)  return $"Agent {id} \"{r.Title}\" had already finished.";
            r.Cancelled = true;
            r.Delivered = true;   // nothing left to hand over
            r.Cts.Cancel();
            return $"Agent {id} \"{r.Title}\" cancelled.";
        }
    }

    internal static bool HasUnwaited(Thread parent)
    {
        if (!byThread.TryGetValue(parent.Key, out ThreadRuns? state))
            return false;
        lock (state) return state.Runs.Any(r => r.Finished && !r.Delivered);
    }

    /// <summary>Results that finished without anyone waiting, marked delivered as they're taken. Folded into
    /// the parent at its next step boundary. Null when there's nothing new.</summary>
    internal static string? TakeUnwaitedResults(Thread parent)
    {
        if (!byThread.TryGetValue(parent.Key, out ThreadRuns? state))
            return null;
        List<string> reports = new();
        lock (state)
        {
            foreach (Run r in state.Runs.Where(r => r.Finished && !r.Delivered))
            {
                reports.Add(r.Report());
                r.Delivered = true;
            }
            Prune(state);
        }
        return reports.Count == 0
            ? null
            : "[Results from agents you started, which finished while you weren't waiting]\n" + string.Join("\n\n", reports);
    }

    // Drop delivered runs; ids keep counting up so a stale id can't point at a new agent.
    private static void Prune(ThreadRuns state) => state.Runs.RemoveAll(r => r.Finished && r.Delivered);
}
