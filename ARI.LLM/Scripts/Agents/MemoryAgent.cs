using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ARI.BrainVault;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal abstract class MemoryAgent : Agent
{
    /// ##########################
    ///     Walk knobs (const so they're easy to tune; raise as the vault grows)
    /// ##########################
    // How many top-degree nodes are candidate seeds.
    protected const int SEED_COUNT           = 50;
    // BFS hops out from a seed.
    protected const int WALK_DEPTH            = 2;
    // Most nodes in a neighbourhood skeleton.
    protected const int WALK_CAP              = 50;
    // Hard cap on epochs, one commit each.
    protected const int DEFAULT_MAX_EPOCHS    = 100;
    // Consecutive no-change epochs mean converged, so stop early.
    protected const int CONVERGED_AFTER       = 3;
    // Consecutive stalled epochs mean bail.
    protected const int STALL_LIMIT           = 5;

    // Built for Refactor's whole-note rewrites, before Engram's 3-stage redesign.
    internal virtual bool BlocksWriteOverExisting => true;
    /// ##########################


    /// ##########################
    ///     Per-turn guard state
    /// ##########################
    internal virtual int ReadCeiling => 3;
    // The git ritual is free and never counts.
    internal virtual int? EpochToolCeiling => 8;

    internal sealed class MemoryTurnState : ToolTurnState
    {
        // Set after commit when StopAfterCommit; withdraws tools for the rest of the turn.
        public bool Cancelled;
        // A git diff since the last mutation.
        public bool DiffViewedSinceWrite;
        // A git commit landed this epoch.
        public bool Committed;
        // Total tool calls this epoch, for logging.
        public int  ToolCalls;
        // Read, mutation and search calls; these drive the breaker.
        public int  WorkCalls;
        // Notes read this epoch.
        public readonly HashSet<string> ReadPaths = new(StringComparer.OrdinalIgnoreCase);
    }

    internal override bool ToolsCancelled(ToolTurnState state)
        => state is MemoryTurnState m && m.Cancelled;

    internal override bool ShouldBreak(Thread thread, ToolTurnState state, bool productiveBatch)
    {
        if (state is not MemoryTurnState m)
            return false;
        // The epoch's work is done, so end now instead of another LLM round.
        if (m.Committed && StopAfterCommit)
        {
            Shared.Logger.LogInformation("[{Agent}] commit landed — ending epoch (skipping the empty post-commit turn).", Name);
            return true;
        }
        if (EpochToolCeiling is int ceiling && m.WorkCalls >= ceiling)
        {
            Shared.Logger.LogWarning("[{Agent}] circuit breaker: {N} work tool calls this epoch — ending turn.", Name, m.WorkCalls);
            return true;
        }
        return false;
    }
    internal override ToolTurnState NewTurnState() => new MemoryTurnState();

    // So training can read the walk's actual reasoning.
    internal override bool LogReasoning => true;

    protected static string? ArgPath(string argsJson)
    {
        try { using JsonDocument d = JsonDocument.Parse(argsJson);
              return d.RootElement.TryGetProperty("path", out JsonElement p) ? p.GetString()?.Trim() : null; }
        catch { return null; }
    }

    protected static string? GitCommand(string toolName, string argsJson)
    {
        if (toolName != "git")
            return null;
        try { using JsonDocument d = JsonDocument.Parse(argsJson);
              return d.RootElement.TryGetProperty("command", out JsonElement c) ? c.GetString()?.Trim() : null; }
        catch { return null; }
    }

    // One logical change per epoch.
    internal virtual bool StopAfterCommit => true;

    // Set at wire-up so a walk's internal threads show in the DTI.
    [JsonIgnore] internal ConcurrentDictionary<string, Thread>? Registry { get; set; }

    // Fired per stream delta so the DTI refreshes.
    [JsonIgnore] internal Action<string>? Notify { get; set; }

    protected void PublishForInspection(Thread parent)
    {
        Registry?.TryAdd(parent.Key, parent);
        parent.RaiseUpdated();
    }

    internal override string? OnToolCall(Thread thread, ToolTurnState state, string toolName, string callId, string argsJson)
    {
        if (state is not MemoryTurnState m)
            return null;

        if (GitCommand(toolName, argsJson) == "commit" && !m.DiffViewedSinceWrite)
            return "[System: review the change with git diff before committing so you commit exactly what you intended.]";

        // Rewriting a live note over and over loses what was in it.
        if (toolName == "write_file" && BlocksWriteOverExisting)
        {
            string? wpath = ArgPath(argsJson);
            if (wpath is not null)
            {
                string abs = Path.Combine(Brain.VaultRoot, wpath);
                if (File.Exists(abs))
                {
                    Shared.Logger.LogInformation("[{Agent}] write guard: blocked wholesale write_file of existing note {Path}.", Name, wpath);
                    return $"[System: {wpath} already exists — do NOT write_file over it (that replaces the whole file and destroys its frontmatter/structure). Make your change with edit_file on the specific lines instead. write_file is only for a note that does not exist yet.]";
                }
            }
        }

        // Re-reads are blocked since the content is already in context.
        if (toolName == "read_file")
        {
            string? path = ArgPath(argsJson);
            if (path is not null && m.ReadPaths.Contains(path))
            {
                Shared.Logger.LogInformation("[{Agent}] read guard: blocked RE-READ of {Path}.", Name, path);
                return $"[System: you already read {path} this epoch — its content is above in the conversation. Do not re-read it; use what you have.]";
            }
            if (m.ReadPaths.Count >= ReadCeiling)
            {
                Shared.Logger.LogInformation("[{Agent}] read guard: ceiling hit ({N} reads) — forcing action.", Name, m.ReadPaths.Count);
                return $"[System: you have read {m.ReadPaths.Count} notes — enough context. Make the ONE change now (edit_file/write_file/move_file/delete_file/merge_notes), then git diff and git commit; or reply 'no change'. Do not read more.]";
            }
        }
        return null;
    }

    internal override string OnToolResult(Thread thread, ToolTurnState state, string toolName, string argsJson, string result)
    {
        if (state is MemoryTurnState m)
        {
            m.ToolCalls++;
            // Or a commit could never happen.
            string? gitCommand = GitCommand(toolName, argsJson);
            bool gitRitual = gitCommand is "status" or "diff" or "log" or "commit";
            if (!gitRitual)
                m.WorkCalls++;
            string snip = result.Length > 90 ? result[..90].Replace("\n", " ") : result.Replace("\n", " ");
            Shared.Logger.LogInformation("[{Agent}] tool #{N} {Tool} → {Result}", Name, m.ToolCalls, toolName, snip);
            if (toolName is "write_file" or "edit_file" or "move_file" or "delete_file" or "merge_notes")
            {
                m.DiffViewedSinceWrite = false;
                // The file's line numbers just shifted.
                string? edited = ArgPath(argsJson);
                if (edited is not null)
                    m.ReadPaths.Remove(edited);
            }
            else if (toolName == "read_file")
            {
                // A read window or error delivers no content, so it doesn't count as a read.
                string? path = ArgPath(argsJson);
                if (path is not null && result.TrimStart().StartsWith("[file:", StringComparison.Ordinal))
                    m.ReadPaths.Add(path);
            }
            else if (gitCommand == "diff")
                m.DiffViewedSinceWrite = true;
            else if (gitCommand == "commit" && result.StartsWith("Committed", StringComparison.Ordinal))
            {
                m.Committed = true;
                if (StopAfterCommit)
                    m.Cancelled = true;
            }
        }
        return result;
    }
    /// ##########################


    /// ##########################
    ///     Tool registration
    /// ##########################
    protected virtual void RegisterTools(Thread thread, string persistentDir, CancellationToken ct)
    {
        string root = Brain.VaultRoot;
        thread.FilesystemRoot = root;
        thread.IsBrainVault = true;
        thread.Ct = ct;

        ServerFileSystem fs = new(root, ct, brainVault: true);
        new Read(fs).Register(thread);
        new WriteFile(fs).Register(thread);
        new EditFile(fs).Register(thread);
        new MoveFile(fs).Register(thread);
        new DeleteFile(fs).Register(thread);
        new ListDirectory(fs).Register(thread);
        // Alias-aware.
        new SearchBrain().Register(thread);
        new SearchFiles(fs).Register(thread);
        new FindFiles(fs).Register(thread);

        new ListTools(thread).Register(thread);
        new RequestTools(thread).Register(thread);
        foreach (string group in PreloadedTools ?? [])
            ToolFactories.LoadGroup(group, thread);

        new Neighbours().Register(thread);
        new MergeNotesTool().Register(thread);
    }
    /// ##########################


    /// ##########################
    ///     The walk
    /// ##########################
    protected enum EpochOutcome { Committed, NoChange, Stalled }

    protected virtual EpochOutcome AssessEpoch(Thread thread)
    {
        bool committed = thread.History.OfType<Response>()
            .SelectMany(r => r.Trace ?? Enumerable.Empty<TraceStep>())
            .Any(s => s.Kind == TraceKind.ToolResult && s.Name == "git"
                      // Only a commit returns this.
                      && (s.Text?.StartsWith("Committed", StringComparison.Ordinal) ?? false));
        if (committed)
            return EpochOutcome.Committed;

        string finalText = thread.History.OfType<Response>().LastOrDefault()?.ContentText ?? string.Empty;
        return System.Text.RegularExpressions.Regex.IsMatch(finalText, @"\bno\s+change(s)?\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            ? EpochOutcome.NoChange
            : EpochOutcome.Stalled;
    }

    protected static bool EpochCalled(Thread thread, string tool) =>
        thread.History.OfType<Response>()
            .SelectMany(r => r.Trace ?? Enumerable.Empty<TraceStep>())
            .Any(s => s.Kind == TraceKind.ToolResult && s.Name == tool);
    /// ##########################
}
