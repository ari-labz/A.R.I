using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

public abstract class Agent
{
    /// ##########################
    ///     JSON-serialised fields (common to all agents)
    /// ##########################
    public string Name { get; init; } = "";
    public string ServerName { get; set; } = "";
    public string AgentPrompt { get; set; } = "";
    public Dictionary<string, string>? PromptTemplates { get; set; }
    
    // Tool groups registered eagerly (skips the request_tools round-trip). Null/empty = defer all.
    public string[]? PreloadedTools { get; init; }
    // An agent that may look but not change anything: it only ever sees (and can only call) tools whose access is Read.
    public bool ReadOnly { get; init; }
    // Inference queue priority (see InferencePriority) — higher runs first, ties break FIFO. Unset (0)
    // sits between Normal and Background: live-facing agents don't need to state one, background writers
    // (Engram, Refactor, Curiosity) set a negative value so they never delay a live reply.
    public int Priority { get; init; }
    public bool Enabled { get; init; }
    public int BudgetResponse { get; init; } = -1;
    public int MaxToolCalls { get; set; }
    public bool Think { get; set; }
    /// <summary>When set, overrides the global ReasoningEffortStore level for this agent's requests.</summary>
    public string? ReasoningEffortOverride { get; init; }
    /// <summary>Thinking tokens allowed per step before she is told to act; 0 = no limit. Set in Agents.json.</summary>
    public int BudgetThinking { get; init; }
    // Resolved to Slot (and id_slot) at bind time. Empty = the agent belongs to its server and each turn takes a free slot there.
    public string? SlotName { get; set; }
    public SamplerSettings? SamplerSettings { get; set; }
    // A slot may be configured bigger than the server it runs on (a raised slot limit, a smaller -c): never budget past the server's real
    // context, or the request is refused with exceed_context_size instead of being compacted to fit.
    [JsonIgnore] internal int BudgetContext => ClampToServer(Slot?.ContextLimit ?? (Floating ? Server?.FreeLanes().Select(l => l.ContextLimit).DefaultIfEmpty(0).Max() ?? 0 : 0));
    private int ClampToServer(int budget) => Server?.ContextSize is > 0 and var size && budget > size ? size : budget;

    /// <summary>Bound to a server rather than a slot: each turn runs on whichever of the server's free slots suits it (see Server.PickLane).</summary>
    [JsonIgnore] internal bool Floating { get; set; }

    // Compaction: off by default. When on, stubs oldest tool outputs one at a time, once usage exceeds
    // CompactHighPct of the bound slot's context, until it drops under CompactLowPct — both percentages
    // (0-100) of BudgetContext. An agent that doesn't support compaction (one-shot, no long tool-call
    // history) relies on the server's --context-shift as its only safety net instead.
    public bool SupportsCompaction { get; init; }
    public int CompactHighPct { get; init; } = 80;
    public int CompactLowPct { get; init; } = 60;
    public bool NativeTools { get; init; } = true;

    // Prepends Ari's persona as a stable prefix; set on user-facing agents, false on autonomic agents.
    public bool UsePersona { get; init; }
    /// ##########################


    /// ##########################
    ///     Runtime-only
    /// ##########################
    [JsonIgnore] public string Endpoint { get; internal set; } = "";
    [JsonIgnore] internal Server?    Server { get; set; }
    [JsonIgnore] internal NamedSlot? Slot   { get; set; }
    [JsonIgnore] internal LLMQueue? Queue { get; set; }

    /// <summary>The slot this agent runs the thread on: its own bound slot, or, when that slot is in a pool, the lane the
    /// thread has been given in it (see <see cref="NamedSlot.Pool"/>).</summary>
    private NamedSlot? LaneFor(Thread thread) =>
        Floating && Server is not null ? Server.AssignedLane(thread.PoolLanes)
        : Slot is null || Server is null ? Slot : Server.LaneFor(Slot, thread.PoolLanes);

    /// <summary>Called when the processing phase changes for a thread. Set by LLMModule to update the watch-stream status.</summary>
    [JsonIgnore] internal Action<string, ThreadPhase>? OnPhaseChange { get; set; }

    [JsonIgnore] internal virtual int  MemoryLimit => 0;  // 0 = unlimited
    internal virtual bool SuppressLog => false;
    [JsonIgnore] internal virtual bool LogReasoning    => false;
    /// ##########################


    /// ##########################
    ///     Constants
    /// ##########################
    private const int    CHARS_PER_TOKEN     = 4;   // measured rate for real code
    private const double TOKEN_WARNING_RATIO = 0.8;
    private const int    COMPACT_KEEP_RECENT = 3;   // never stub the N most recent tool outputs
    private const int MAX_DEGRADE_EVENTS = 5;
    private const int    MAX_BUDGET_CONTINUES = 3;   // a spent reply budget is continued this many times before the turn ends
    private const double BUDGET_GRACE        = 1.25; // past this share of the budget it stops even mid-sentence
    private const int AVERAGE_RESPONSE_WINDOW = 25;
    private const string ATTACHMENT_DIVIDER  = "-------------------";
    private const int MAX_IMAGES_SHOWN = 4;
    private static readonly TimeSpan sendLockTimeout = TimeSpan.FromSeconds(90);
    private const double CONTEXT_CHAR_MULTIPLIER = 3.5;

    // Thinking budgets live in Agents.json: BudgetThinking per agent, in tokens per step (a tool call starts a fresh
    // step). Above 0, ARI steers her to act when it runs out and llama.cpp caps it (thinking_budget_tokens); 0 = no
    // limit for that agent. History: a 512-token Dialogue cap once cut replies short and looped as each cutoff
    // restarted the thought, so keep budgets well above normal thinking length (check DTI before lowering them).
    /// <summary>Thought in one step past which she is stopped, whatever the budgets say (also capped at a third of the slot).</summary>
    private const int RUNAWAY_THINK_TOKENS = 16000;
    private const string RUNAWAY_STEER_MESSAGE =
        "[System: You have been thinking for a very long time in this one step. Stop thinking now. Act on what you have: call the tool you need, or answer.]";

    // Sent as a user message when the thinking budget runs out, at the end of the sentence in progress.
    // It must leave acting on the table: the old server-side wording demanded a finished reply, so a turn
    // that still needed a tool answered "..." instead of calling it.
    private const string BUDGET_STEER_MESSAGE =
        "[Thinking budget spent] Stop reasoning now and act on what you have. Your reasoning so far is preserved " +
        "above as <think> — do not repeat or re-derive it. If you need a tool, call it — " +
        "tool calls do not draw on the thinking budget. If you already have what you need, write the reply " +
        "itself; it has its own separate budget. Do not draft or rehearse the reply inside your thinking, and " +
        "do not stall: writing to the user ends the turn, so a holding message throws away everything you found.";

    private readonly HttpClient httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    /// ##########################


    /// ##########################
    ///     Context-building hooks
    /// ##########################
    internal virtual string PersistentContext(Thread thread)    => "";
    internal virtual string DynamicContext(Thread thread, bool lastStepToolOnly) => "";
    /// <summary>Values for the {tokens} in this agent's system prompt during one pipeline run. Set by the pipeline around the call, so
    /// a prompt can hold {topic} or {memory} and have it filled in; a token with no value stays as written.</summary>
    internal static readonly AsyncLocal<IReadOnlyDictionary<string, string>?> PromptTokens = new();

    internal virtual string BuildSystemPrompt(Thread thread) =>
        PromptTokens.Value is { } tokens ? PipelineGraph.Fill(AgentPrompt, tokens) : AgentPrompt;

    internal string ResolveTemplate(string key, string fallback, params (string Token, string Value)[] tokens)
    {
        string text = PromptTemplates is not null && PromptTemplates.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : fallback;
        foreach ((string token, string value) in tokens)
            text = text.Replace($"{{{token}}}", value);
        return text;
    }

    internal virtual SamplerSettings ResolveSampler(Thread thread) => new();
    /// ##########################


    /// ##########################
    ///     Tool-loop hooks
    /// ##########################
    // Created fresh per Prompt turn — one agent instance can serve many threads concurrently.
    internal class ToolTurnState { }
    internal virtual ToolTurnState NewTurnState() => new();
    internal virtual void OnBatchStart(ToolTurnState state) { }
    // Per-delta veto fired while tool args are streaming in; return an abort message to cancel, null to continue.
    internal virtual string? OnToolStreaming(Thread thread, ToolTurnState state, string name, string partialArgs) => null;
    internal Func<Thread, ToolTurnState, string, string, string?>? OnToolStreamingPipeline { get; set; }
    internal virtual void OnToolAdded(ToolTurnState state, List<object> messages, string toolName, string callId, string argsJson, string result, int addedIndex) { }
    internal virtual bool ShouldBreak(Thread thread, ToolTurnState state, bool productiveBatch) => false;
    // Agent-level cancellation of the tool loop (e.g. after a commit). Checked at loop top and nudge gate.
    internal virtual bool ToolsCancelled(ToolTurnState state) => false;

    public (int Used, int Limit) GetContextStats(Thread? thread)
    {
        if (thread is null)
            return (0, BudgetContext);
        int maxChars = BudgetContext > 0 ? (int)(BudgetContext * CONTEXT_CHAR_MULTIPLIER) : 0;
        List<ThreadMessage> ctx = thread.GetChatHistory(MemoryLimit, maxChars);
        int chars = 0;
        foreach (ThreadMessage m in ctx)
            chars += (m.Username?.Length ?? 0) + 2 + (m.Content?.Length ?? 0);
        return (chars / CHARS_PER_TOKEN, BudgetContext);
    }
    /// ##########################


    /// ##########################
    ///     Lifecycle events
    /// ##########################
    // Each event: agent-layer virtual fires first (subclasses override), pipeline delegate sees the result.
    // null return = no-op / pass through; non-null = intercept/transform/redirect.

    internal virtual string OnPrompt(Thread thread, string prompt, PromptOptions opts) => prompt;
    internal Func<Thread, string, PromptOptions, string>? OnPromptPipeline { get; set; }

    // Non-null = redirect back into thinking (TalkingAgent uses this for speech steering).
    internal virtual string? OnStreamingDelta(Thread thread, string delta) => null;
    internal Func<Thread, string, string?>? OnStreamingDeltaPipeline { get; set; }

    // Non-null = interrupt reasoning and inject a redirect message.
    internal virtual string? OnThinkingDelta(Thread thread, string delta) => null;
    internal Func<Thread, string, string?>? OnThinkingDeltaPipeline { get; set; }

    // Non-null = short-circuit the tool without executing it.
    /// <summary>Whether this agent may use a registered tool on this thread. A read-only agent, or any agent on a thread with
    /// no user attached to approve things (a pipeline's background step), gets only tools that declare Read access; a tool
    /// registered without a declared access (a client's own) counts as one that changes things.</summary>
    private bool MayUse(Thread thread, string toolName) =>
        !(ReadOnly || thread.ReadOnlyTools) || (thread.toolAccess.TryGetValue(toolName, out ToolAccess access) && access == ToolAccess.Read);

    internal virtual string? OnToolCall(Thread thread, ToolTurnState state, string name, string callId, string argsJson) => null;
    internal Func<Thread, string, string, string?>? OnToolCallPipeline { get; set; }

    internal virtual string OnToolResult(Thread thread, ToolTurnState state, string name, string argsJson, string result) => result;
    internal Func<Thread, string, string, string>? OnToolResultPipeline { get; set; }

    // Non-null = inject and restart the loop. Role is "user" by default; override UseSystemContinuation
    // to inject as "system" instead (used by Dreamer — no actual user is driving the loop).
    internal virtual bool UseSystemContinuation => false;
    internal virtual string? OnStepComplete(Thread thread, string stepText, bool hadTools) => null;
    internal Func<Thread, string, bool, string?>? OnStepCompletePipeline { get; set; }

    // null = suppress nudge; non-null = use as nudge text.
    internal virtual string? OnNudge(Thread thread, string nudge) => nudge;
    internal Func<Thread, string, string?>? OnNudgePipeline { get; set; }

    internal virtual string OnResponse(Thread thread, string response) => response;
    internal Func<Thread, string, string>? OnResponsePipeline { get; set; }
    /// ##########################


    /// ##########################
    ///     Send loop
    /// ##########################
    internal virtual async Task Steer(Thread thread, string steering) { }
    internal virtual void Cancel(Thread thread) { }

    internal async Task<string> Prompt(Thread thread, string prompt, PromptOptions opts)
    {
        // Bounded so a stuck prior turn fails loudly instead of hanging every future message forever.
        bool acquired = await thread.sendLock.WaitAsync(sendLockTimeout, opts.Ct);
        if (!acquired)
            throw new TimeoutException("ARI is still finishing a previous message on this thread — please wait a moment and try again.");
        // Tools that block (wait_for_agent) watch thread.Ct, so it must be this turn's token for stop to reach them.
        if (opts.Ct.CanBeCanceled)
            thread.Ct = opts.Ct;
        try
        {
            return await Send(thread, prompt, opts);
        }
        catch (OperationCanceledException)
        {
            thread.liveCallInfo = null;
            if (!thread.preserveOnCancel)
            {
                if (thread.streamingResponse is not null)
                    thread.History.Remove(thread.streamingResponse);
                if (thread.History.Count > 0 && thread.History[^1] is Prompt)
                    thread.History.RemoveAt(thread.History.Count - 1);
            }
            else if (thread.streamingResponse is not null)
            {
                thread.streamingResponse.Content   = ContentBlock.Parse(thread.streamedText);
                thread.streamingResponse.Reasoning = string.IsNullOrEmpty(thread.streamedReasoning) ? null : thread.streamedReasoning;
                thread.streamingResponse.State     = State.Cancelled;
            }
            thread.preserveOnCancel  = false;
            thread.streamingResponse = null;
            throw;
        }
        catch (Exception ex)
        {
            if (thread.streamingResponse is not null)
            {
                thread.streamingResponse.Content = ContentBlock.Parse(
                    string.IsNullOrWhiteSpace(thread.streamedText)
                        ? $"[Error: {ex.Message}]"
                        : thread.streamedText);
                thread.streamingResponse.State = State.Error;
                thread.RaiseUpdated();
            }
            thread.streamingResponse = null;
            throw;
        }
        finally
        {
            thread.liveCallInfo = null;
            thread.sendLock.Release();
            thread.OnGenerationAborted();
        }
    }

    /// <summary>Wall-clock split of one turn (#35 v2). Prefill = request sent → first delta of each request
    /// (the server reading the prompt). Thinking/Typing tick ONLY while deltas are actually arriving — an
    /// inter-delta gap over 2s is a server stall or tool wait and counts toward no bucket. The thinking
    /// budget compares against Thinking, never total elapsed, so a slow prefill can no longer eat the
    /// model's thinking allowance (a 223s prefill once consumed a 30s budget before the model said a word).</summary>
    private sealed class TurnClock
    {
        public double Prefill, Thinking, Typing;
        private DateTime sent;
        private DateTime? lastDelta;

        public void RequestSent() { sent = DateTime.UtcNow; lastDelta = null; }

        // Timing only. The user-facing phase indicator is NOT derived from here — it is driven by
        // semantic events (see SetPhase), because a content delta can carry stripped special
        // tokens or leaked tool-call text that never reaches the user and must not read as Typing.
        public void Mark(bool reasoning, bool isContent)
        {
            DateTime now = DateTime.UtcNow;
            if (lastDelta is null)
            {
                Prefill += (now - sent).TotalSeconds;
            }
            else
            {
                double gap = (now - lastDelta.Value).TotalSeconds;
                if (gap <= 2)
                {
                    if (reasoning) Thinking += gap;
                    else if (isContent) Typing += gap;
                }
            }
            lastDelta = now;
        }
    }

    /// <summary>Sets the user-facing status indicator to what she is doing right now: Reading while a request
    /// prefills (Researching when it's reading web results), Thinking on reasoning or while writing a tool call,
    /// Typing only once real reply text reaches the user, and Researching / Generating / Waiting / Working while a
    /// tool runs. It moves in any direction; only an actual change is sent.</summary>
    /// <summary>The reflect stage: a person-facing reply of any length that trips a banned phrase, or a long one, is read by the Reflector
    /// (as a chat reply, or in a code thread as a report to check against the tool output). Each edit it returns is sent to the app first
    /// as a [REWRITE] line, so the old text is seen being struck and the new typed, then made in the reply.</summary>
    private async Task ReflectStage(Turn turn, Thread thread, string userPrompt, Func<string, Task>? userDelta)
    {
        Reflector? reflector = Reflector.Current;
        if (reflector is null || !UsePersona || thread.Internal || turn.Ct.IsCancellationRequested)
            return;
        if (thread.Pipeline is not (ThreadPipeline.Dialogue or ThreadPipeline.Code) || ReferenceEquals(this, reflector))
            return;
        ReflectSettings.Values settings = ReflectSettings.Load();
        if (!settings.Enabled)
            return;

        // Paragraphs already sent for review while she wrote: let those reviews finish and make their edits first.
        try { await turn.ReflectChain; } catch { }
        await ApplyPendingEdits(turn, thread, waitForAnimation: true);

        const string ARI_PREFIX = "ARI: ";
        string toolFacts = ToolFacts(turn, out bool changedFiles);
        // A code thread, or a chat in which she changed files, is a report on work: it is checked against what the tools showed. Only
        // reading something (an attached file, a web page) leaves a chat a chat, so what she says about it isn't audited like a work report.
        bool work = thread.Pipeline == ThreadPipeline.Code || changedFiles;
        string whole = turn.ResponseBuilder.ToString();
        // In chat only the part not yet reviewed is read now; a report on work is checked whole, against the evidence.
        string reply = work ? whole : whole[Math.Clamp(turn.ReflectedChars, 0, whole.Length)..];
        if (reply.StartsWith(ARI_PREFIX, StringComparison.OrdinalIgnoreCase))
            reply = reply[ARI_PREFIX.Length..];
        reply = reply.TrimEnd();
        List<string> hits = settings.BannedPhrases.Where(b => reply.Contains(b, StringComparison.OrdinalIgnoreCase)).ToList();
        // Changing files and then saying it works is the claim that most needs checking, so even a short report on that is read.
        int minChars = work && changedFiles ? 40 : settings.MinChars;
        if (reply.Length == 0 || (reply.Length < minChars && hits.Count == 0))
            return;
        if (work && !settings.VerifyWork)
            return;

        SetPhase(turn, ThreadPhase.Thinking);
        string evidence = work ? (toolFacts.Length > 0 ? toolFacts + "\n" : "") + ToolEvidence(turn) : "";
        List<ReplyEdit> edits = await reflector.Review(work ? ReflectMode.Work : ReflectMode.Chat, AssistantName.Name, userPrompt, reply, evidence, hits, turn.Ct, work ? EarlierExchanges(thread) : "");
        if (edits.Count == 0)
            return;

        Reflector.Record(thread.Key, work ? ReflectMode.Work : ReflectMode.Chat, edits);
        foreach (ReplyEdit edit in edits) turn.PendingEdits.Enqueue(edit);
        await ApplyPendingEdits(turn, thread, waitForAnimation: true);
    }

    private static readonly HashSet<string> changeTools = new(StringComparer.OrdinalIgnoreCase) { "edit_file", "edit_files", "write_file", "edit_xlsx", "edit_docx", "write_xlsx", "write_docx", "write_pptx", "write_pdf", "delete_file", "move_file" };
    private static readonly HashSet<string> runTools    = new(StringComparer.OrdinalIgnoreCase) { "shell", "shell_session", "run_command", "build_project", "run_code" };

    /// <summary>Hard facts about this turn that need no judgement, worked out from the order the tools ran in: whether files were changed,
    /// and whether anything was built, tested or run after the last change. Empty when no tool ran at all.</summary>
    private static string ToolFacts(Turn turn, out bool changedFiles)
    {
        int lastChange = -1, lastRun = -1, changes = 0, tools = 0, i = 0;
        foreach (object m in turn.Messages)
        {
            i++;
            try
            {
                JsonElement el = JsonSerializer.SerializeToElement(m);
                if (!el.TryGetProperty("role", out JsonElement role) || role.GetString() != "tool")
                    continue;
                string name = el.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                string content = el.TryGetProperty("content", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                tools++;
                bool ok = !content.StartsWith("Error", StringComparison.OrdinalIgnoreCase) && !content.StartsWith("[Blocked", StringComparison.OrdinalIgnoreCase) && !content.StartsWith("[Error", StringComparison.OrdinalIgnoreCase);
                if (changeTools.Contains(name) && ok)
                {
                    lastChange = i;
                    changes++;
                }
                if (runTools.Contains(name))
                    lastRun = i;
            }
            catch { }
        }
        changedFiles = changes > 0;
        if (tools == 0)
            return "";
        StringBuilder facts = new();
        facts.AppendLine(changes == 0 ? "FACT: no file was changed this turn."
            : lastRun > lastChange
                ? $"FACT: {changes} file change(s) were made, and a command (build, test or run) was run after the last one."
                : $"FACT: {changes} file change(s) were made, and NO build, test or command was run after them. Nothing shows the changes compile, pass tests or work.");
        foreach (string line in RunAndChangeFacts(turn)) facts.AppendLine(line);
        return facts.ToString().TrimEnd();
    }

    private static readonly Regex exitCodeRx =
        new(@"exit(?:\s*code)?\s*[:=]?\s*(-?\d+)", RegexOptions.IgnoreCase);

    /// <summary>One FACT line per file changed and per command run, from the turn's own trace: which files, where each command ran
    /// (the server or the user's computer), its exit code and its last lines. The reviewer can then check a claim like "the build
    /// passed" or "i ran it on your mac" against what actually happened, with no judgement needed.</summary>
    private static List<string> RunAndChangeFacts(Turn turn)
    {
        List<string> lines = [];
        HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
        string? pendingName = null, pendingArgs = null;
        foreach (TraceStep step in turn.Trace.ToList())
        {
            if (step.Kind == "tool_call")
            {
                pendingName = step.Name;
                pendingArgs = step.Args;
                continue;
            }
            if (step.Kind != "tool_result" || step.Name != pendingName)
                continue;
            string name = step.Name ?? "", result = step.Text ?? "";
            string Arg(string key)
            {
                try { using JsonDocument d = JsonDocument.Parse(pendingArgs ?? "{}"); return d.RootElement.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : ""; }
                catch { return ""; }
            }
            bool failed = result.StartsWith("Error", StringComparison.OrdinalIgnoreCase) || result.StartsWith("[Error", StringComparison.OrdinalIgnoreCase)
                       || result.StartsWith("[Blocked", StringComparison.OrdinalIgnoreCase) || result.StartsWith("[System", StringComparison.OrdinalIgnoreCase);
            if (changeTools.Contains(name) && !failed && Arg("path") is { Length: > 0 } path) files.Add(path);
            if (runTools.Contains(name))
            {
                string where = name == "run_command" ? "on the user's computer (desktop app)" : "on the server";
                string what  = Arg("command") is { Length: > 0 } cmd ? $"`{(cmd.Length > 120 ? cmd[..120] + "…" : cmd)}`" : name;
                Match? code = exitCodeRx.Matches(result).LastOrDefault();
                string exit = failed ? "it did not run (refused or failed to start)" : code is not null ? $"exit code {code.Groups[1].Value}" : "exit code not shown";
                string tail = string.Join(" | ", result.Trim().Split('\n').TakeLast(3).Select(l => l.Trim()).Where(l => l.Length > 0));
                if (tail.Length > 300)
                    tail = tail[^300..];
                lines.Add($"FACT: ran {what} {where}: {exit}. Last output: {tail}");
            }
            pendingName = null;
        }
        if (files.Count > 0) lines.Insert(0, "FACT: files changed this turn: " + string.Join(", ", files.Take(20)) + (files.Count > 20 ? $" (+{files.Count - 20} more)" : "") + ". No other file was changed.");
        if (lines.Count > 25) lines = [.. lines.Take(5), $"FACT: ({lines.Count - 10} more commands not listed)", .. lines.TakeLast(5)];
        return lines;
    }

    /// <summary>Makes the edits the Reflector has asked for. Called only from the stream loop and the end of the turn, so nothing else is
    /// changing the reply. Each is announced to the app first, so it can strike the old words, delete them and type the new ones.</summary>
    private static readonly Regex modelMarker = new(@"<!--ari-[^>]*-->", RegexOptions.Compiled);
    private const int MAX_REFLECT_DELETE = 200;
    // a reply that is nothing but a call ("list_tools()") is a tool call written as text, whatever tools the turn has
    private static readonly Regex bareCall = new(@"^[a-z_][a-z0-9_]*\([^\n]*\)$", RegexOptions.Compiled);   // characters one edit may delete outright: about a sentence

    private async Task ApplyPendingEdits(Turn turn, Thread thread, bool waitForAnimation)
    {
        const string ARI_PREFIX = "ARI: ";
        while (turn.PendingEdits.TryDequeue(out ReplyEdit? edit))
        {
            string current = turn.ResponseBuilder.ToString();
            int at = current.IndexOf(edit.Old, StringComparison.Ordinal);
            // gone or ambiguous by now
            if (at < 0 || current.IndexOf(edit.Old, at + 1, StringComparison.Ordinal) >= 0)
                continue;
            // The reflector corrects a claim; it never takes a reply away. A big plain deletion, or an edit that would leave the reply
            // mostly or wholly gone, is refused: losing the reply is worse than any wording it was fixing.
            int after = current.Length - edit.Old.Length + edit.New.Length;
            turn.PeakReplyLength = Math.Max(turn.PeakReplyLength, current.Length);
            if ((edit.New.Trim().Length == 0 && edit.Old.Length > MAX_REFLECT_DELETE) || after < turn.PeakReplyLength * .6 || after < 20)
            {
                Shared.Logger.LogInformation("[{Agent}] ({Thread}) reflector edit refused (would remove too much of the reply): \"{Old}\"", Name, thread.Key, edit.Old.Length > 120 ? edit.Old[..120] + "…" : edit.Old);
                continue;
            }
            if (turn.Control is not null) await turn.Control($"[REWRITE]{edit.Old}\u0001{edit.New}\u0001{ReflectSettings.Load().EditStyle}");
            if (waitForAnimation) await Task.Delay(Math.Min(4000, 700 + edit.Old.Length * 12 + edit.New.Length * 25), turn.Ct);
            turn.ResponseBuilder.Remove(at, edit.Old.Length).Insert(at, edit.New);
            if (at < turn.ReflectedChars)
                turn.ReflectedChars += edit.New.Length - edit.Old.Length;
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) reply edited by the reflector: \"{Old}\" -> \"{New}\"", Name, thread.Key, edit.Old, edit.New);
            if (turn.Control is not null)
            {
                string visible = turn.ResponseBuilder.ToString();
                if (visible.StartsWith(ARI_PREFIX, StringComparison.OrdinalIgnoreCase))
                    visible = visible[ARI_PREFIX.Length..];
                if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString() + visible);
            }
        }
    }

    /// <summary>While she is still writing, hands each finished paragraph (or a long run of sentences) to the Reflector in the background.
    /// The edits come back through <see cref="Turn.PendingEdits"/> and are made on the next token, so the app sees her reply being
    /// corrected as it is written, like a shared document with a second author.</summary>
    private void StartLiveReflect(Turn turn, Thread thread)
    {
        Reflector? reflector = Reflector.Current;
        if (reflector is null || !UsePersona || thread.Internal || thread.Pipeline != ThreadPipeline.Dialogue || ReferenceEquals(this, reflector))
            return;
        // A pipeline with its own reviewer on this reply does the reviewing; two reviewers editing one reply would fight.
        if (ReviewLoop.Active.Value is { } loop && ReferenceEquals(loop.Chat, thread)) return;
        ReflectSettings.Values settings = ReflectSettings.Load();
        if (!settings.Enabled)
            return;

        string text = turn.ResponseBuilder.ToString();
        // the reply was moved on (a tool call); this is a new stretch
        if (turn.ReflectedChars > text.Length)
            turn.ReflectedChars = 0;
        string unread = text[turn.ReflectedChars..];
        if (unread.Length < settings.LiveMinChars)
            return;

        int cut = unread.LastIndexOf("\n\n", StringComparison.Ordinal);
        if (cut >= 0)
            cut += 2;
        else if (unread.Length >= settings.LiveMinChars * 3)
        {
            int s = new[] { unread.LastIndexOf(". ", StringComparison.Ordinal), unread.LastIndexOf("! ", StringComparison.Ordinal), unread.LastIndexOf("? ", StringComparison.Ordinal) }.Max();
            if (s >= 0)
                cut = s + 2;
        }
        if (cut < settings.LiveMinChars)
            return;

        string chunk = unread[..cut].Trim();
        if (chunk.StartsWith("ARI: ", StringComparison.OrdinalIgnoreCase))
            chunk = chunk[5..];
        turn.ReflectedChars += cut;
        string userMessage = turn.Messages.Count > 0 ? LastUserText(turn) : "";
        List<string> hits = settings.BannedPhrases.Where(b => chunk.Contains(b, StringComparison.OrdinalIgnoreCase)).ToList();
        turn.ReflectChain = turn.ReflectChain.ContinueWith(async _ =>
        {
            try
            {
                foreach (ReplyEdit edit in await reflector.Review(ReflectMode.Chat, AssistantName.Name, userMessage, chunk, "", hits, turn.Ct))
                    turn.PendingEdits.Enqueue(edit);
            }
            catch (Exception) { /* a review that fails just leaves the paragraph as written */ }
        }, TaskScheduler.Default).Unwrap();
    }

    private static string LastUserText(Turn turn)
    {
        foreach (object m in Enumerable.Reverse(turn.Messages))
        {
            try
            {
                JsonElement el = JsonSerializer.SerializeToElement(m);
                if (el.TryGetProperty("role", out JsonElement r) && r.GetString() == "user" && el.TryGetProperty("content", out JsonElement c) && c.ValueKind == JsonValueKind.String)
                    return c.GetString() ?? "";
            }
            catch { }
        }
        return "";
    }

    /// <summary>What the tools returned this turn, shortened, for the reflector to check claims against.</summary>
    /// <summary>The last few exchanges before this turn, clipped, so the reviewer knows what the work was for.</summary>
    private static string EarlierExchanges(Thread thread)
    {
        try
        {
            var items = thread.History.Where(h => h is LLM.Prompt or Response).TakeLast(6).ToList();
            StringBuilder sb = new();
            foreach (ThreadItem? h in items)
            {
                string who = h is Prompt ? "User" : "Her";
                string text = h is Prompt p ? p.Text : Regex.Replace(((Response)h).ContentText, "<!--.*?-->", "");
                if (text.Length > 400)
                    text = text[..400] + "…";
                sb.AppendLine($"{who}: {text}");
            }
            return sb.ToString().TrimEnd();
        }
        catch { return ""; }
    }

    // How much of each tool result the work reviewer sees. Too little and true claims look unsupported (a caller listed in
    // the middle of a result was once deleted from a correct answer because the reviewer only saw the ends).
    private const int EVIDENCE_CHARS = 2400;

    private static string ToolEvidence(Turn turn)
    {
        StringBuilder sb = new();
        foreach (object m in turn.Messages.TakeLast(40))
        {
            try
            {
                JsonElement el = JsonSerializer.SerializeToElement(m);
                if (!el.TryGetProperty("role", out JsonElement role) || role.GetString() != "tool")
                    continue;
                string name = el.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "tool" : "tool";
                string content = el.TryGetProperty("content", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                sb.AppendLine($"[{name}] {(content.Length > EVIDENCE_CHARS ? content[..(EVIDENCE_CHARS * 2 / 3)] + " …[cut]… " + content[^(EVIDENCE_CHARS / 3)..] : content)}");
            }
            catch { }
        }
        return sb.ToString().TrimEnd();
    }

    private void SetPhase(Turn turn, ThreadPhase phase)
    {
        if (phase == turn.LastPhase)
            return;
        turn.LastPhase = phase;
        OnPhaseChange?.Invoke(turn.Thread.Key, phase);
    }

    /// <summary>The phase while a tool runs.</summary>
    private static ThreadPhase ToolPhase(string name, string argsJson) => name switch
    {
        _ when WebRoles.IsWeb(name)  => ThreadPhase.Researching,
        "generate_image"             => ThreadPhase.Generating,
        "wait_for_agent"             => ThreadPhase.Waiting,
        _ when PluginTools.Find(name)?.Tool.Waits?.Invoke(argsJson) == true => ThreadPhase.Waiting,
        _                            => ThreadPhase.Working,
    };
    /// ##########################


    /// ##########################
    ///     Per-turn state
    /// ##########################
    // Holds all mutable state for one Prompt() call so it can be passed between
    // StreamStep / ProcessStep / ExecuteTools without a parameter explosion.
    private sealed class Turn
    {
    /// ##########################


        /// ##########################
        ///     Identity
        /// ##########################
        internal readonly Thread Thread;
        internal readonly PromptOptions Opts;
        internal readonly string Username;
        internal readonly bool ChatHidden;
        internal readonly CancellationToken Ct;
        internal CancellationToken StepCt;   // Ct plus the queue's preempt switch, renewed each step
        /// ##########################


        /// ##########################
        ///     Budgets
        /// ##########################
        internal int ThinkBudget;
        internal int RespBudget;
        internal int MaxTokens;       // == RespBudget — the reply's own ceiling, never a think+reply sum
        internal int ContentTokens;   // running estimate of reply tokens only (reasoning excluded)
        internal bool ReplyBudgetHit; // reply reached RespBudget — stop the step, keep what was written
        internal int  VisibleChars;      // prose already committed to the reply this window; tool markers, diffs and reasoning never count
        internal bool BudgetReached;     // the budget is spent — stop at the next sentence end instead of mid-thought
        internal int  BudgetContinues;   // how many times a spent budget was answered with "keep going"
        /// ##########################


        /// ##########################
        ///     System block
        /// ##########################
        internal string BaseSystem   = "";
        internal string ThinkSuffix  = "";
        /// ##########################


        /// ##########################
        ///     Message list (grows across steps)
        /// ##########################
        internal readonly List<object> Messages = new();
        /// ##########################


        /// ##########################
        ///     Tool state
        /// ##########################
        internal readonly ToolTurnState ToolTurn;
        internal readonly List<(int Index, string CallId, string Name, string? Path)> ToolResultSlots = new();

        // Image tool results waiting to be flushed into the next user message as image_url content-parts.
        internal readonly List<ToolResult> PendingImages = new();
        internal object[]? ToolSchemas;   // rebuilt each step by PrepareStep()
        /// ##########################


        /// ##########################
        ///     Step flags (reset each StreamStep)
        /// ##########################
        internal Dictionary<int, (string Id, string Name, StringBuilder Args)> PendingCalls = new();
        internal Dictionary<int, string> StreamingMarkers = new();
        internal string? FinishReason;
        internal (string Id, string Name, string Args, string Error)? EarlyAbort;
        internal int? RunawayCall;
        internal bool ContentRunaway;
        internal bool SteeringRedirect;
        internal bool ThinkingRedirect;
        internal bool TextToolLeak;
        internal bool ResponseContentStarted;
        internal bool     RunawaySteered;         // the runaway-thinking steer was sent this step
        internal bool     SpeakerPrefixChecked;   // the very start of the reply has been checked for a leading "ARI:"
        internal int ReasoningStartLen;
        internal bool LastStepToolOnly;
        internal TraceStep? LiveReasoning;
        internal TraceStep? LiveText;
        /// ##########################


        /// ##########################
        ///     Counters
        /// ##########################
        internal int ToolCallCount;
        internal readonly Dictionary<string, int> CallCounts = new(StringComparer.Ordinal);   // TurnLimits bookkeeping
        // Searching and reading are budgeted apart — see the research gate in ExecuteTools.
        internal int  ProductiveSearches;    // searches that actually returned something usable
        internal int  PagesRead;             // page reads (fetch_page) this turn
        internal bool SearchSoftGateFired;
        internal bool SearchBlocked;         // web search tools withdrawn from the schema
        internal bool ReadBlocked;           // fetch_page withdrawn from the schema
        internal int ParseFailures;
        internal int ConsecutiveFallbacks;
        internal int TextToolLeakRetries;
        internal int ContinueNudges;
        internal int DegradeEvents;

        // Pending think-redirect: buffered until a sentence boundary is observed.
        internal string? PendingThinkRedirect;
        /// ##########################


        /// ##########################
        ///     Thinking budget (enforced here, not by llama-server)
        /// ##########################
        // Reasoning chars for the CURRENT step only — the budget is per generation, not per turn.
        internal int StepReasoningChars;
        internal bool BudgetSteerQueued;   // soft limit hit; wrap-up steer waiting on a sentence boundary
        internal bool BudgetHardCut;       // 1.5x the budget spent — steer forced without waiting
        /// ##########################


        /// ##########################
        ///     Output builders
        /// ##########################
        internal readonly StringBuilder ResponseBuilder = new();
        // Live reflect: paragraphs are read by the Reflector while she is still writing, and its edits wait here until the stream loop,
        // the only thing that changes the reply, makes them.
        internal int  ReflectedChars;                                       // how much of the reply has been handed to the Reflector
        internal Task ReflectChain = Task.CompletedTask;                    // reviews run one after another
        internal readonly System.Collections.Concurrent.ConcurrentQueue<ReplyEdit> PendingEdits = new();
        internal int PeakReplyLength;
        internal bool EmptyRetried;   // the longest the reply has been: the reflector's edits are measured against it, so many small cuts can't empty it
        internal Func<string, Task>? Control;                               // the app's own channel, for [REWRITE] lines
        internal readonly StringBuilder ContentBuilder = new();
        internal readonly StringBuilder ReasoningBuilder = new();
        /// ##########################


        /// ##########################
        ///     UI card deferred flips
        /// ##########################
        internal readonly List<(string Active, string Done)> PendingPrefillFlips = new();
        /// ##########################


        /// ##########################
        ///     Telemetry
        /// ##########################
        internal readonly TurnClock Clock = new();
        internal readonly Stopwatch Stopwatch = Stopwatch.StartNew();
        internal DateTime LastProgressLog = DateTime.UtcNow;
        internal int CompletionTokens;
        internal int PromptTokens;
        internal int PrefilledTokens = -1;
        internal double PrefillTokPerSec;
        internal int ReasoningChars;
        internal bool WasThinking;
        internal int EstimatedTextTokens;
        internal bool HadImages;
        /// ##########################


        /// ##########################
        ///     Response tracking
        /// ##########################
        // Not readonly: a mid-turn user interjection splits the turn into consecutive responses, so this
        // is repointed at the fresh response the continuation streams into (see SplitResponse).
        internal Response AriResponse;
        internal readonly List<TraceStep> Trace;
        /// ##########################


        /// ##########################
        ///     Session recording
        /// ##########################
        // Step index and the previous cumulative counters, so each recorded step reports its own
        // token and clock cost rather than the running total.
        internal SessionRecorder.Run? Rec;
        internal int RecStep;
        internal int RecPrevCompletion;
        internal double RecPrevPrefill;
        internal double RecPrevThinking;
        internal double RecPrevTyping;
        /// ##########################


        /// ##########################
        ///     Streaming callback
        /// ##########################
        internal Func<string, Task>? OnDelta;
        internal Func<string, Task>? OnTextDelta;
        internal readonly StringBuilder TextOnlyBuilder = new();
        /// ##########################


        /// ##########################
        ///     Phase tracking
        /// ##########################
        internal ThreadPhase LastPhase = ThreadPhase.Idle;
        // The last tool batch fetched web results, so the next request's prefill is reading them.
        internal bool ReadingWebResults;
        /// ##########################


        /// ##########################
        ///     Loop control
        /// ##########################
        // True while the outer turn loop should keep running (more steps needed).
        internal bool IsStreaming = true;

        internal Turn(Thread thread, PromptOptions opts, Response ariResponse, List<TraceStep> trace,
            ToolTurnState toolTurn, Func<string, Task>? onDelta)
        {
            Thread      = thread;
            Opts        = opts;
            Username    = opts.Username;
            ChatHidden  = opts.ChatHidden;
            Ct          = opts.Ct;
            AriResponse = ariResponse;
            Trace       = trace;
            ToolTurn    = toolTurn;
            OnDelta     = onDelta;
            OnTextDelta = opts.OnTextDelta;
        }
        /// ##########################
    }

    // One parsed SSE chunk from an open HTTP stream. Advance() reads the next chunk into
    // CurrentDoc; Dispose() closes the stream.
    private sealed class Step : IDisposable
    {
        private readonly Stream stream;
        private readonly StreamReader reader;
        internal         JsonDocument? CurrentDoc;

        internal Step(Stream stream, StreamReader reader)
        {
            this.stream = stream;
            this.reader = reader;
        }

        internal async Task<bool> IsStreaming(CancellationToken ct)
        {
            CurrentDoc?.Dispose();
            CurrentDoc = null;
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data: "))
                    continue;
                string payload = line["data: ".Length..];
                if (payload == "[DONE]")
                    return false;
                try   { CurrentDoc = JsonDocument.Parse(payload); return true; }
                catch { continue; }
            }
            return false;
        }

        public void Dispose()
        {
            CurrentDoc?.Dispose();
            reader.Dispose();
            stream.Dispose();
        }
    }

    private async Task<string> Send(Thread thread, string prompt, PromptOptions opts)
    {
        List<Attachment> msgAtts = PrepareUserTurn(thread, prompt, opts);

        prompt = OnPrompt(thread, prompt, opts);
        if (OnPromptPipeline is not null)
            prompt = OnPromptPipeline(thread, prompt, opts);
        if (!SuppressLog)
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) prompt\n\"{Prompt}\"", Name, thread.Key, prompt);

        /// ##########################
        ///     Build turn
        /// ##########################
        Response       ariResponse = new() { Timestamp = DateTime.Now, IsVisible = !opts.ChatHidden };
        List<TraceStep> trace      = new() { new TraceStep { Kind = "prompt", Text = prompt } };
        ariResponse.Trace = trace;
        thread.History.Add(ariResponse);
        thread.RaiseUpdated();
        thread.streamingResponse = ariResponse;
        thread.streamedText      = "";
        thread.streamedReasoning = "";

        Func<string, Task>? userDelta = opts.OnDelta;
        Func<string, Task>? onDelta   = async text => {
            // A split just happened: tell the client to finalize the current bubble, show the interjection,
            // and open a new one — before the continuation's content arrives.
            if (thread.PendingSplitNotice is { } notice)
            {
                thread.PendingSplitNotice = null;
                if (userDelta is not null) await userDelta("[SPLIT]" + notice);
            }
            // Write to whichever response is currently streaming — SplitResponse repoints this mid-turn.
            if (thread.streamingResponse is { } sr) sr.StreamText = text;
            if (!opts.ChatHidden)
            {
                thread.streamedText = text;
                thread.RaiseStreaming(text);
            }
            if (userDelta is not null) await userDelta(text);
        };

        Turn turn = new(thread, opts, ariResponse, trace, NewTurnState(), onDelta);
        turn.Control = userDelta;
        /// ##########################


        /// ##########################
        ///     Token budgets
        /// ##########################
        // The global reasoning-effort dial scales the thinking cap universally: low ×1 (anchor), medium ×2.5,
        // high ×5. Applied to the resolved base budget so an agent's own tuning is preserved. This single
        // scaled value flows on to BuildRequest as thinking_budget_tokens, so the server cap and ARI's own
        // steer/cut stay in lockstep. See Documentation/Server/ARI.LLM/Reasoning-Effort.
        int baseThinkBudget = opts.ThinkingBudget > 0 ? opts.ThinkingBudget : BudgetThinking;
        // The whole dial — multiplier and wire field — only touches models that support reasoning_effort,
        // so a stale "High" can't inflate a non-supporting model's cap with no steering to match it.
        double effortMult = Server?.ActiveModel?.SupportsReasoningEffort == true ? ReasoningEffortStore.Multiplier : 1.0;
        turn.ThinkBudget = Think && baseThinkBudget > 0 ? (int)Math.Round(baseThinkBudget * effortMult) : 0;
        turn.RespBudget  = opts.MaxTokensOverride != 0 ? opts.MaxTokensOverride : BudgetResponse;
        // The two budgets are deliberately NOT summed into a single wire limit. Thinking is capped
        // server-side by thinking_budget_tokens; the reply then gets its own full RespBudget, counted
        // from the first content token and enforced in the stream loop. Summing them made max_tokens a
        // shared pool, so a think that ran long — which it does by design, since it is allowed to finish
        // its sentence past the budget — silently ate the reply's allowance.
        turn.MaxTokens   = turn.RespBudget;
        /// ##########################


        /// ##########################
        ///     Session record
        /// ##########################
        // Opened here rather than in a pipeline so it covers every agent unconditionally — the
        // dialogue agent, Memory's recall, Context's summariser, Engram's sweep, a Coder sub-thread.
        turn.Rec = SessionRecorder.BeginRun(Name, thread, prompt, turn.MaxTokens, turn.ThinkBudget,
            Think && Server?.ActiveModel?.SupportsReasoningEffort == true ? (ReasoningEffortOverride ?? ReasoningEffortStore.Level) : null);
        /// ##########################


        /// ##########################
        ///     System block & messages
        /// ##########################
        int maxChars = BudgetContext > 0 ? (int)(BudgetContext * 3.5) : 0;
        (turn.BaseSystem, turn.ThinkSuffix) = BuildSystemBlock(thread, turn.ThinkBudget, turn.RespBudget, Think);
        turn.Messages.AddRange(BuildMessages(thread, prompt, opts, msgAtts, maxChars, turn.BaseSystem, turn.ThinkSuffix));
        /// ##########################


        /// ##########################
        ///     Telemetry bootstrap
        /// ##########################
        foreach (object m in turn.Messages)
            turn.EstimatedTextTokens += (ContentOf(m)?.Length ?? 0) / CHARS_PER_TOKEN;
        turn.HadImages = msgAtts.Any(a => a.IsImage);
        if (thread.liveCallInfo is { } existing)
        {
            existing.EstimatedInputTokens = turn.EstimatedTextTokens;
            existing.OutputTokenLimit     = turn.MaxTokens;
            existing.HadImages            = turn.HadImages;
        }
        else
        {
            thread.liveCallInfo = new LiveCallInfo(Name, thread.Key, turn.EstimatedTextTokens, turn.MaxTokens, BudgetContext, hadImages: turn.HadImages);
        }

        string responseText;
        try
        {
            // A Turn spans the full agent response — multiple LLM round-trips until no tool calls remain.
            // A Step is one LLM request/response cycle; it streams until the model stops generating.
            while (turn.IsStreaming)
            {
                // Before taking the slot: summarising runs a request of its own, which needs the slot free.
                await SummaryCompact(turn, thread);

                // Acquired per step, not once for the whole turn — a long-held lock across a many-step
                // background turn (Engram, Refactor) would still stall a live reply queued behind it. Per-
                // step acquisition bounds the worst case to one step's generation time, and is released
                // below before tool execution, which is file/network I/O, not GPU work, and shouldn't hold
                // the inference slot while it runs.
                // A pooled slot has a queue per lane, so two conversations on different lanes generate at the same time.
                NamedSlot? lane = Floating && Server is not null ? Server.PickLane(thread.PoolLanes, turn.EstimatedTextTokens + turn.MaxTokens) : LaneFor(thread);
                bool pooled = lane is not null && Server is not null && (Floating || Server.IsPooled(lane));
                if (pooled)
                    Server!.LaneBusy(lane!, 1);
                LLMQueue? stepQueue = pooled ? Server!.QueueForLane(lane!) : Queue;
                LLMQueue.Slot? slot;
                try { slot = stepQueue is not null ? await stepQueue.AcquireAsync((InferencePriority)Priority, turn.Ct) : null; }
                catch { if (pooled) Server!.LaneBusy(lane!, -1); throw; }
                using CancellationTokenSource stepCts = slot is null
                    ? CancellationTokenSource.CreateLinkedTokenSource(turn.Ct)
                    : CancellationTokenSource.CreateLinkedTokenSource(turn.Ct, slot.Preempted);
                turn.StepCt = stepCts.Token;
                int reasoningMark = turn.ReasoningBuilder.Length, contentMark = turn.ContentBuilder.Length;

                // The slot must be released no matter how this step ends — a thrown or cancelled
                // step (e.g. a dream turn interrupted by user activity) must never leak the queue's
                // single running slot, or every later caller on this server hangs forever waiting
                // for a slot that's already been abandoned.
                try
                {
        /// ##########################


                    /// ##########################
                    ///     Prepare step
                    /// ##########################
                    // Refresh system message, rebuild tool list (may be exhausted),
                    // compact if context is full, inject dynamic context, serialise.
                    PrepareStep(turn);
                    string json = BuildRequest(turn);

                    if (turn.Opts.WarmOnly)
                    {
                        System.Text.Json.Nodes.JsonObject warm = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
                        warm["stream"] = false;
                        warm.Remove("stream_options");
                        warm["n_predict"] = 0;
                        using HttpResponseMessage warmed = await httpClient.PostAsync($"{Endpoint}/v1/chat/completions",
                            new StringContent(warm.ToJsonString(), Encoding.UTF8, "application/json"), turn.Ct);
                        Shared.Logger.LogInformation("[{Agent}] warmed the shared prompt ({Status}).", Name, (int)warmed.StatusCode);
                        return "";
                    }
                    /// ##########################


                    /// ##########################
                    ///     Stream
                    /// ##########################
                    Step? step;
                    try
                    {
                        step = await OpenStep(turn, json);
                        // HTTP error recovery; hint injected, retry
                        if (step is null)
                            continue;
                        using (step)
                            while (await step.IsStreaming(turn.StepCt))
                            {
                                await ProcessDelta(turn, step);
                                if (turn.ContentRunaway)           break;
                                if (turn.ReplyBudgetHit)           break;
                                if (turn.SteeringRedirect)         break;
                                if (turn.ThinkingRedirect)         break;
                                if (turn.EarlyAbort is not null)   break;
                                if (turn.RunawayCall  is not null)  break;
                                if (turn.TextToolLeak)             break;
                            }
                    }
                    catch (OperationCanceledException) when (slot is { Preempted.IsCancellationRequested: true } && !turn.Ct.IsCancellationRequested)
                    {
                        // A live reply is waiting on this server. Drop this step's partial output and queue
                        // again; llama.cpp keeps the prompt it already read, so the retry only regenerates.
                        turn.ReasoningBuilder.Length = Math.Min(reasoningMark, turn.ReasoningBuilder.Length);
                        turn.ContentBuilder.Length   = Math.Min(contentMark, turn.ContentBuilder.Length);
                        turn.PendingCalls.Clear();
                        turn.StreamingMarkers.Clear();
                        Shared.Logger.LogInformation("[{Agent}] ({Thread}) step preempted by a live reply — requeued.", Name, turn.Thread.Key);
                        continue;
                    }
                    /// ##########################


                    /// ##########################
                    ///     Process result
                    /// ##########################
                    await ProcessStep(turn);
                    /// ##########################
                }
                finally
                {
                    slot?.Dispose();
                    if (pooled)
                        Server!.LaneBusy(lane!, -1);
                }

                if (turn.IsStreaming && turn.PendingCalls.Count > 0)
                    await ExecuteTools(turn);
            }

            if (FlushPrefillFlips(turn) && turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());

            // A pipeline with a reviewer wired to this reply runs its loop here, inside the turn, so each fix is seen being made.
            bool reviewed = false;
            if (ReviewLoop.Active.Value is { } loop && ReferenceEquals(loop.Chat, thread) && !turn.Ct.IsCancellationRequested)
            {
                reviewed = true;
                const string ARI_PREFIX = "ARI: ";
                string Visible() { string v = turn.ResponseBuilder.ToString(); return (v.StartsWith(ARI_PREFIX, StringComparison.OrdinalIgnoreCase) ? v[ARI_PREFIX.Length..] : v).Trim(); }
                try
                {
                    SetPhase(turn, ThreadPhase.Thinking);
                    await loop.Run(Visible,
                        async edits => { foreach (ReplyEdit e in edits) turn.PendingEdits.Enqueue(e); await ApplyPendingEdits(turn, thread, waitForAnimation: true); },
                        marker => turn.ContentBuilder.Append(marker), turn.Ct);
                    if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString() + Visible());
                }
                catch (OperationCanceledException) when (turn.Ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { Shared.Logger.LogWarning("[{Agent}] ({Thread}) review loop failed: {Err}", Name, thread.Key, ex.Message); }
            }

            // Before the reply is final, a separate agent reads it. If it finds something wrong, the app shows the fix being made.
            if (!reviewed) try { await ReflectStage(turn, thread, prompt, userDelta); }
            catch (OperationCanceledException) when (turn.Ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { Shared.Logger.LogWarning("[{Agent}] ({Thread}) reflect stage failed: {Err}", Name, thread.Key, ex.Message); }

            turn.Stopwatch.Stop();
            responseText = CleanResponse(turn.ContentBuilder, turn.ResponseBuilder);

            responseText = OnResponse(thread, responseText);
            if (OnResponsePipeline is not null)
                responseText = OnResponsePipeline(thread, responseText);

            FinalizeResponse(thread, prompt, opts, responseText, turn.AriResponse, turn.ReasoningBuilder,
                turn.Clock, turn.Stopwatch.Elapsed.TotalSeconds,
                turn.CompletionTokens, turn.PromptTokens, turn.PrefilledTokens, turn.PrefillTokPerSec,
                turn.MaxTokens, turn.EstimatedTextTokens, turn.HadImages, trace, turn.ResponseBuilder,
                turn.ToolCallCount, turn.FinishReason);
        }
        catch (Exception ex)
        {
            // A cancelled or failed run is the interesting one to replay later — close the record
            // with the reason rather than leaving a run that just stops mid-file.
            SessionRecorder.EndRun(turn.Rec, null, ex);
            throw;
        }
        finally
        {
            // A message that arrived after the last step was never folded in. Keep it in the chat, so it isn't lost
            // and the next turn reads it.
            while (turn.Thread.Interjections.TryDequeue(out (string User, string Text, List<Attachment> Attachments, string? ClientId) late))
            {
                turn.Thread.History.Add(new Prompt { AuthorName = late.User, Text = late.Text, ClientId = late.ClientId, Attachments = late.Attachments.Count > 0 ? late.Attachments : null });
                SessionRecorder.ChatLine(turn.Thread, turn.Thread.Key, late.User, late.Text, late.Attachments, "while ARI was replying");
            }
            OnPhaseChange?.Invoke(turn.Thread.Key, ThreadPhase.Idle);
        }

        SessionRecorder.EndRun(turn.Rec, responseText);
        return responseText;
    }

    /// ##########################
    ///     User interjections ("stop and read this, then continue")
    /// ##########################
    // Framing wrapped around a mid-turn message so the model folds it into what it was already doing rather
    // than treating it as a brand-new request. Reused by both drain points (step boundary + mid-stream).
    /// <summary>Drains pending interjections into both the model-facing steer text and the raw user text +
    /// username for the visible split. Returns null when the queue is empty.</summary>
    private (object Model, string Raw, string User, List<Attachment> Attachments, string? ClientId)? TakeInterjections(Thread thread)
    {
        if (thread.Interjections.IsEmpty)
            return null;
        List<string> parts = new(); List<string> raw = new(); List<Attachment> attachments = new(); string user = ""; string? clientId = null;
        while (thread.Interjections.TryDequeue(out (string User, string Text, List<Attachment> Attachments, string? ClientId) m))
        {
            parts.Add(string.IsNullOrWhiteSpace(m.User) ? m.Text : $"{m.User}: {m.Text}");
            raw.Add(m.Text);
            attachments.AddRange(m.Attachments);
            if (user.Length == 0)
                user = m.User;
            clientId ??= m.ClientId;
        }
        if (parts.Count == 0)
            return null;
        string model = "[The user jumped in mid-response — read this, then continue what you were doing, "
                     + "folding in the new information. Do not restart from scratch.]\n" + string.Join("\n", parts);
        return (WithAttachments(thread, model, attachments), string.Join("\n", raw), user, attachments, clientId);
    }

    /// <summary>The content of a user message with its attachments: text files inline, and images shown to the model
    /// when this server has vision (otherwise, or past <see cref="MAX_IMAGES_SHOWN"/>, a note to read_file them). Images
    /// are only ever shown on the turn they arrive; replayed history carries just the text, so they're paid for once.
    /// A plain string when there are no attachments.</summary>
    private object WithAttachments(Thread thread, string text, IReadOnlyList<Attachment> attachments)
    {
        if (attachments.Count == 0)
            return text;

        bool hasVision = Server?.VisionEnabled == true && Server.ActiveModel?.MmprojPath is { Length: > 0 };
        List<Attachment> texts  = attachments.Where(a => !a.IsImage).ToList();
        List<Attachment> images = attachments.Where(a => a.IsImage).ToList();
        List<Attachment> shown  = hasVision ? images.Take(MAX_IMAGES_SHOWN).ToList() : new();

        StringBuilder sb = new();
        sb.AppendLine("[Files attached to this message]");
        foreach (Attachment a in texts)
        {
            sb.AppendLine($"--- {a.Name} ---");
            sb.AppendLine(a.Content);
            sb.AppendLine("---");
        }
        if (texts.Count > 0 && thread.tools.Count > 0)
            sb.AppendLine("(The text files above are already provided inline — do not call read_file for them.)");
        foreach (Attachment a in images)
            sb.AppendLine(shown.Contains(a)
                ? $"- {a.Name} (image) — attached below."
                : $"- {a.Name} (image) — saved to your workspace; use read_file to view it.");
        sb.AppendLine(ATTACHMENT_DIVIDER);

        string withNotes = $"{sb.ToString().TrimEnd()}\n\n{text}";
        if (shown.Count == 0)
            return withNotes;

        List<object> parts = new() { new { type = "text", text = withNotes } };
        foreach (Attachment a in shown)
            parts.Add(new { type = "image_url", image_url = new { url = $"data:{a.MimeType};base64,{a.Content}" } });
        return parts;
    }

    /// <summary>A mid-turn interjection is a boundary in the visible thread: finalize the response so far as
    /// its own completed bubble, drop the user's message into history at that point, then open a fresh
    /// response for the continuation to stream into — so the thread reads chronologically top to bottom.
    /// Skipped when the current segment has no visible content yet, which would leave an empty bubble; then
    /// the interjection just folds into the ongoing response.</summary>
    private static void SplitResponse(Turn turn, string username, string rawText, List<Attachment> attachments, string? clientId)
    {
        Thread thread    = turn.Thread;
        Prompt interject = new() { AuthorName = username, Text = rawText, ClientId = clientId, Attachments = attachments.Count > 0 ? attachments : null };
        string safeText  = rawText.Replace("\n", " ").Replace("\r", " ");   // keep it one SSE line
        string segText   = CleanResponse(turn.ContentBuilder, turn.ResponseBuilder);

        // The chat log reads in order too: what she'd said so far, then the message that cut in.
        if (!string.IsNullOrWhiteSpace(segText))
            SessionRecorder.ChatLine(thread, thread.Key, "ARI", segText);
        SessionRecorder.ChatLine(thread, thread.Key, username, rawText, attachments, "while ARI was replying");

        if (string.IsNullOrWhiteSpace(segText))
        {
            // Nothing rendered yet — don't leave an empty bubble. Slot the interjection in BEFORE the current
            // response so it reads user → interjection → response, and let that same response stream below it.
            int idx = thread.History.IndexOf(turn.AriResponse);
            if (idx >= 0)
                thread.History.Insert(idx, interject); else thread.History.Add(interject);
            thread.PendingSplitNotice = $"before\u0001{username}\u0001{clientId}\u0001{safeText}";
            thread.RaiseUpdated();
            return;
        }

        // There is content — finalize it as an earlier (footer-less) segment and open a new one below the
        // interjection for the continuation.
        turn.AriResponse.Content    = ContentBlock.Parse(segText);
        turn.AriResponse.State      = State.Complete;
        turn.AriResponse.StreamText = null;
        turn.AriResponse.Continued  = true;   // an earlier segment — no timestamp/feedback footer

        thread.History.Add(interject);

        Response next = new() { IsVisible = turn.AriResponse.IsVisible, Trace = turn.Trace };
        thread.History.Add(next);
        thread.streamingResponse = next;
        turn.AriResponse         = next;

        turn.ContentBuilder.Clear();
        turn.ResponseBuilder.Clear();
        // \u0001 separates username from text; newlines stripped so it stays one SSE line.
        thread.PendingSplitNotice = $"split\u0001{username}\u0001{clientId}\u0001{safeText}";
        thread.RaiseUpdated();
    }

    private void PrepareStep(Turn turn)
    {
        Thread thread = turn.Thread;

        // Between tool rounds: fold in anything the user typed while the previous step was running, as a
        // user message before the next request. Mid-think interjections are handled in ProcessDelta instead.
        if (TakeInterjections(thread) is { } inj)
        {
            SplitResponse(turn, inj.User, inj.Raw, inj.Attachments, inj.ClientId);
            turn.Messages.Add(new { role = "user", content = inj.Model });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) folded in a user interjection at step boundary.", Name, thread.Key);
        }

        // Subagent results and sub-thread reports nobody waited for arrive here: mid-turn if one finishes between tool rounds, or at the
        // first step of the next turn.
        if (!thread.Internal && ParentReports.TakeAll(thread.Key) is { } reports)
        {
            turn.Messages.Add(new { role = "user", content = reports });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) folded in sub-thread reports at step boundary.", Name, thread.Key);
        }
        if (!thread.Internal && SubagentManager.TakeUnwaitedResults(thread) is { } agentResults)
        {
            turn.Messages.Add(new { role = "user", content = agentResults });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) folded in subagent results at step boundary.", Name, thread.Key);
        }

        // Refresh system message so per-turn budget numbers are current.
        turn.Messages[0] = new { role = "system", content = turn.BaseSystem + turn.ThinkSuffix };

        if (SupportsCompaction)
            Compact(turn.Messages, turn.ToolResultSlots, BudgetContext, CompactHighPct, CompactLowPct, thread.Snapshots);

        bool toolsExhausted = ToolsCancelled(turn.ToolTurn) || (MaxToolCalls > 0 && turn.ToolCallCount >= MaxToolCalls);
        turn.ToolSchemas = null;
        if (!toolsExhausted && thread.tools.Count > 0)
        {
            List<object> schemas = new();
            foreach ((string name, (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) tool) in thread.tools)
            {
                // Hard research gate: withdraw whichever half of the web tools is spent, so reading
                // survives a search block and she can still finish the job from what she already found.
                if (turn.SearchBlocked && WebRoles.IsSearch(name))
                    continue;
                if (turn.ReadBlocked   && WebRoles.IsRead(name))
                    continue;
                if (!MayUse(thread, name))
                    continue;
                schemas.Add(tool.Schema);
            }
            turn.ToolSchemas = schemas.ToArray();
        }

        if (thread.liveCallInfo is { } lci)
        {
            long totalChars = 0;
            foreach (object m in turn.Messages) totalChars += ContentOf(m)?.Length ?? 0;
            lci.EstimatedInputTokens = (int)(totalChars / CHARS_PER_TOKEN);
        }

        if (!SuppressLog && turn.ToolCallCount == 0)
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) {Tools}", Name, thread.Key,
                turn.ToolSchemas is not null ? $"{turn.ToolSchemas.Length} tool(s) available: {string.Join(", ", thread.tools.Keys)}" : "no tools registered");
    }

    private string BuildRequest(Turn turn)
    {
        Thread thread = turn.Thread;

        // Dynamic context is transient — appended for this request only, removed to keep the prefix cache stable.
        string dynamicBlock    = DynamicContext(thread, turn.LastStepToolOnly);
        bool   dynamicInjected = dynamicBlock.Length > 0;
        if (dynamicInjected) turn.Messages.Add(new { role = "user", content = dynamicBlock });

        if (foldMidSystem)
            FoldMidSystem(turn.Messages);
        Dictionary<string, object?> body = BuildRequest(thread, turn.Messages, turn.MaxTokens, turn.ThinkBudget, turn.Opts.ThinkingBudget, turn.ToolSchemas, Think);

        string json = JsonSerializer.Serialize(body);
        if (!SuppressLog)
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) → request (step {Step}): reply_budget={MT}, tools={N}, msgs={Msgs}, think={Think} (et={ET}/budget={B})",
                Name, thread.Key, turn.ToolCallCount,
                turn.MaxTokens,
                turn.ToolSchemas?.Length ?? 0, turn.Messages.Count,
                Think, body.TryGetValue("enable_thinking", out object? etv) ? etv : "unset",
                body.TryGetValue("thinking_budget_tokens", out object? bv) ? bv : "none");

        // Recorded while the dynamic block is still attached — the digests must describe exactly what
        // the server received, including the transient message that breaks the cached prefix.
        turn.RecStep++;
        SessionRecorder.Request(turn.Rec, turn.RecStep, json, turn.Messages, turn.ToolSchemas, dynamicInjected, turn.MaxTokens);

        if (dynamicInjected)
            turn.Messages.RemoveAt(turn.Messages.Count - 1);

        turn.AriResponse.Data.DebugRequestJson = json;
        return json;
    }

    // Set the first time the server's chat template rejects a system message that isn't first (see OpenStep).
    private volatile bool foldMidSystem;

    /// <summary>Turns every system message after the first into a user message, so strict chat templates accept the request.</summary>
    private static void FoldMidSystem(List<object> messages)
    {
        for (int i = 1; i < messages.Count; i++)
        {
            JsonElement el = JsonSerializer.SerializeToElement(messages[i]);
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("role", out JsonElement role) && role.GetString() == "system"
                && el.TryGetProperty("content", out JsonElement content))
                messages[i] = new { role = "user", content = content.Clone() };
        }
    }

    private async Task<Step?> OpenStep(Turn turn, string json)
    {
        Thread thread = turn.Thread;

        HttpRequestMessage request = new(HttpMethod.Post, $"{Endpoint}/v1/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        turn.Clock.RequestSent();
        SetPhase(turn, turn.ReadingWebResults ? ThreadPhase.Researching : ThreadPhase.Prefilling);
        if (Server is { Status: ServerStatus.Offline, StartError: not null } offline)
            throw new LlmRequestFailedException($"{offline.Name} is offline: {offline.StartError}");
        HttpResponseMessage response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, turn.StepCt);

        if (!response.IsSuccessStatusCode)
        {
            string errBody = "";
            try { errBody = await response.Content.ReadAsStringAsync(turn.Ct); } catch { /* ignore */ }

            if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                && errBody.Contains("Failed to parse tool call arguments", StringComparison.OrdinalIgnoreCase))
            {
                turn.ParseFailures++;
                Degrade(turn);
                if (turn.ParseFailures > 2)
                    throw new LlmRequestFailedException($"Tool call JSON parse failed {turn.ParseFailures} times in a row — aborting to prevent infinite loop.");
                Shared.Logger.LogWarning("[{Agent}] ({Thread}) Tool call JSON parse failure — injecting recovery hint.", Name, thread.Key);
                string hint = "One of your tool call arguments contained characters (such as unescaped double-quotes in XML/XAML content) that made the JSON invalid. " +
                              "Please retry: escape all double-quotes inside string values as \\\" and avoid raw newlines inside JSON strings.";
                turn.Messages.Add(new { role = "user", content = hint });
                return null;
            }

            // Some chat templates (e.g. the official Qwen3 one on some models) refuse any system message that isn't the
            // very first one, and the mode nudge / system continuations are added mid-conversation. Rather than fail,
            // learn it once: send those as user messages from now on, and retry this step.
            if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError && !foldMidSystem
                && errBody.Contains("System message must be at the beginning", StringComparison.OrdinalIgnoreCase))
            {
                foldMidSystem = true;
                Shared.Logger.LogWarning("[{Agent}] ({Thread}) The model's chat template rejects mid-conversation system messages — sending them as user messages instead.", Name, thread.Key);
                FoldMidSystem(turn.Messages);
                return null;
            }

            throw new LlmRequestFailedException($"LLM request failed with status: {response.StatusCode}" + (errBody.Length > 0 ? $" — {errBody[..Math.Min(errBody.Length, 300)]}" : ""));
        }

        // Reset per-step flags before handing the stream to the caller.
        turn.PendingCalls     = new();
        turn.StreamingMarkers = new();
        turn.FinishReason     = null;
        turn.EarlyAbort       = null;
        turn.RunawayCall      = null;
        turn.ContentRunaway   = false;
        turn.ReplyBudgetHit   = false;
        turn.BudgetReached    = false;
        turn.SteeringRedirect = false;
        turn.ThinkingRedirect = false;
        turn.TextToolLeak     = false;
        turn.ResponseContentStarted = false;
        // The thinking budget is per generation, so its counters reset with each new request.
        turn.StepReasoningChars     = 0;
        turn.RunawaySteered         = false;
        turn.BudgetSteerQueued      = false;
        turn.BudgetHardCut          = false;
        turn.ReasoningStartLen      = turn.ReasoningBuilder.Length;
        turn.LiveReasoning          = null;
        turn.LiveText               = null;
        turn.ResponseBuilder.Clear();

        Stream       stream = await response.Content.ReadAsStreamAsync(turn.Ct);
        StreamReader reader = new(stream);
        return new Step(stream, reader);
    }

    private async Task ProcessDelta(Turn turn, Step step)
    {
        Thread      thread = turn.Thread;
        JsonElement root   = step.CurrentDoc!.RootElement;

        if (root.TryGetProperty("usage", out JsonElement usage))
        {
            turn.CompletionTokens += usage.TryGetProperty("completion_tokens", out JsonElement ctEl) ? ctEl.GetInt32() : 0;
            turn.PromptTokens      = usage.TryGetProperty("prompt_tokens",     out JsonElement ptEl) ? ptEl.GetInt32() : 0;
        }

        // prompt_n = tokens actually re-prefilled; the rest is a KV cache hit.
        if (root.TryGetProperty("timings", out JsonElement timings))
        {
            if (timings.TryGetProperty("prompt_n",          out JsonElement pnEl))
                turn.PrefilledTokens  = pnEl.GetInt32();
            if (timings.TryGetProperty("prompt_per_second", out JsonElement ppsEl) && ppsEl.ValueKind == JsonValueKind.Number)
                turn.PrefillTokPerSec = ppsEl.GetDouble();
        }

        if (!root.TryGetProperty("choices", out JsonElement choices) || choices.GetArrayLength() == 0)
            return;

        JsonElement choice = choices[0];
        if (choice.TryGetProperty("finish_reason", out JsonElement frEl) && frEl.ValueKind != JsonValueKind.Null)
            turn.FinishReason = frEl.GetString();

        JsonElement delta = choice.GetProperty("delta");

        // Wall-clock bucketing: the first delta of a request closes its prefill window; after
        // that each delta ticks the thinking or typing clock (stalls tick neither — see TurnClock).
        bool reasoningDelta = delta.TryGetProperty("reasoning_content", out JsonElement rcProbe)
            && rcProbe.ValueKind == JsonValueKind.String && (rcProbe.GetString()?.Length ?? 0) > 0;
        bool contentDelta = delta.TryGetProperty("content", out JsonElement cpProbe)
            && cpProbe.ValueKind == JsonValueKind.String && (cpProbe.GetString()?.Length ?? 0) > 0;
        turn.Clock.Mark(reasoningDelta, contentDelta);

        // Any reasoning token means she is Thinking, immediately.
        if (reasoningDelta)
            SetPhase(turn, ThreadPhase.Thinking);

        if (!SuppressLog)
        {
            DateTime now = DateTime.UtcNow;
            if ((now - turn.LastProgressLog).TotalSeconds >= 3)
            {
                turn.LastProgressLog = now;
                int argChars = 0;
                List<string> callNames = new();
                foreach ((string Id, string Name, StringBuilder Args) call in turn.PendingCalls.Values)
                {
                    argChars += call.Args.Length;
                    callNames.Add(call.Name);
                }
                string tail = turn.ResponseBuilder.Length > 0
                    ? turn.ResponseBuilder.ToString()
                    : (turn.PendingCalls.Count > 0 ? turn.PendingCalls.Values.Last().Args.ToString() : "");
                if (tail.Length > 120)
                    tail = tail[^120..];
                Shared.Logger.LogInformation("[{Agent}] ({Thread}) … decoding: {N} native call(s) [{Names}], {AC} arg chars, {CC} content chars | …{Tail}",
                    Name, thread.Key, turn.PendingCalls.Count, string.Join(",", callNames),
                    argChars, turn.ResponseBuilder.Length, tail.Replace("\n", "\\n"));

                if (Runaway.IsSpiral(turn.ResponseBuilder, out char domChar, out double ratio))
                {
                    Shared.Logger.LogWarning("[{Agent}] ({Thread}) content runaway: '{Char}' is {Pct}% of recent output — aborting generation.",
                        Name, thread.Key, domChar == '\\' ? "\\\\" : domChar.ToString(), (int)(ratio * 100));
                    turn.ContentRunaway = true;
                    return;
                }
            }
        }

        if (delta.TryGetProperty("reasoning_content", out JsonElement reasoning))
        {
            string? thinkDelta = reasoning.GetString();
            if (!string.IsNullOrEmpty(thinkDelta) && !turn.WasThinking)
            {
                if (!Think) Shared.Logger.LogWarning("[{Agent}] ({Thread}) thinking chain detected — <|think_off|> may not be working.", Name, thread.Key);
                else        Shared.Logger.LogInformation("[{Agent}] ({Thread}) reasoning engaged (thinking on).", Name, thread.Key);
                turn.WasThinking = true;
            }
            if (!string.IsNullOrEmpty(thinkDelta))
            {
                turn.ReasoningChars     += thinkDelta.Length;
                turn.StepReasoningChars += thinkDelta.Length;
                turn.ReasoningBuilder.Append(thinkDelta);
                thread.streamedReasoning = turn.ReasoningBuilder.ToString();
                // The DTI reads Reasoning from the Response, so it must be live-updated here too, not just at final commit.
                if (thread.streamingResponse is { } sr) sr.Reasoning = thread.streamedReasoning;
            }
            if (turn.LiveReasoning is null) { turn.LiveReasoning = new TraceStep { Kind = "reasoning", Text = "" }; turn.Trace.Add(turn.LiveReasoning); }
            turn.LiveReasoning.Text = turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen);
            if (!turn.ChatHidden)
                thread.RaiseStreaming(thread.streamedReasoning);
            // Content deltas ping OnDelta on every token (this is what drives the DTI's live watch —
            // see ChatController.Watch / LLMModule.WatchThread); reasoning deltas never did, so a live
            // viewer saw nothing update until real content started. Same call, same payload shape as
            // every content-delta call site below — callers that only care about being pinged (e.g.
            // Engram's Notify) don't inspect the string anyway.
            if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());

            if (!string.IsNullOrEmpty(thinkDelta))
            {
                // User interjection arriving mid-think ("she's spiralling — let me narrow the search"): wait
                // for the end of the current sentence (peek without draining), then capture the reasoning as
                // <think>, fold the message in, and restart the step so she continues the same chain of
                // thought with the new information.
                bool thinkBoundary = thinkDelta.Contains('.') || thinkDelta.Contains('!') || thinkDelta.Contains('?') || thinkDelta.Contains('\n');
                if (turn.PendingThinkRedirect is null && thinkBoundary && thread.HasInterjections
                    && TakeInterjections(thread) is { } midInj)
                {
                    SplitResponse(turn, midInj.User, midInj.Raw, midInj.Attachments, midInj.ClientId);
                    string capturedThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                        ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                        : "";
                    turn.Messages.Add(new { role = "assistant", content = capturedThink });
                    turn.Messages.Add(new { role = "user", content = midInj.Model });
                    turn.ReasoningStartLen = turn.ReasoningBuilder.Length;
                    turn.ThinkingRedirect  = true;
                    Shared.Logger.LogInformation("[{Agent}] ({Thread}) folded in a user interjection mid-think.", Name, thread.Key);
                    return;
                }

                // Thinking budget. The soft limit queues a wrap-up steer that waits for the end of the
                // sentence she is mid-way through, so she is never cut off mid-thought. Only if she keeps
                // going and burns half the budget again on top does the steer get forced through.
                if (turn.ThinkBudget > 0 && !turn.BudgetHardCut)
                {
                    int thoughtTokens = turn.StepReasoningChars / CHARS_PER_TOKEN;
                    if (!turn.BudgetSteerQueued && thoughtTokens >= turn.ThinkBudget)
                    {
                        turn.BudgetSteerQueued    = true;
                        turn.PendingThinkRedirect = BUDGET_STEER_MESSAGE;
                        Shared.Logger.LogInformation("[{Agent}] ({Thread}) thinking budget reached ({N}/{B} tokens) — wrapping up at the end of this sentence.",
                            Name, thread.Key, thoughtTokens, turn.ThinkBudget);
                    }
                    else if (turn.BudgetSteerQueued && thoughtTokens >= turn.ThinkBudget + turn.ThinkBudget / 2)
                    {
                        turn.BudgetHardCut = true;
                        Shared.Logger.LogWarning("[{Agent}] ({Thread}) thinking budget overrun ({N} tokens, limit {B}) — no sentence boundary reached, forcing the wrap-up.",
                            Name, thread.Key, thoughtTokens, turn.ThinkBudget);
                        string hardCutThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                            ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                            : "";
                        turn.Messages.Add(new { role = "assistant", content = hardCutThink });
                        turn.Messages.Add(new { role = "user", content = turn.PendingThinkRedirect ?? BUDGET_STEER_MESSAGE });
                        turn.ReasoningStartLen    = turn.ReasoningBuilder.Length;
                        turn.PendingThinkRedirect = null;
                        turn.ThinkingRedirect     = true;
                        return;
                    }
                }

                // Runaway catch, always on (unlike the budget above): one step of thought should never get near this.
                // First a steer at the next sentence end; if she keeps going a quarter as far again, it is forced.
                {
                    int stepTokens = (turn.ReasoningBuilder.Length - turn.ReasoningStartLen) / CHARS_PER_TOKEN;
                    int ctx        = BudgetContext > 0 ? BudgetContext : 32768;
                    int runaway    = Math.Min(RUNAWAY_THINK_TOKENS, Math.Max(4000, ctx / 3));
                    if (!turn.RunawaySteered && stepTokens >= runaway)
                    {
                        turn.RunawaySteered       = true;
                        turn.PendingThinkRedirect = RUNAWAY_STEER_MESSAGE;
                        Shared.Logger.LogWarning("[{Agent}] ({Thread}) runaway thinking: {N} tokens in one step (limit {L}); steering at the end of this sentence.",
                            Name, thread.Key, stepTokens, runaway);
                    }
                    else if (turn.RunawaySteered && turn.PendingThinkRedirect == RUNAWAY_STEER_MESSAGE && stepTokens >= runaway + runaway / 4)
                    {
                        Shared.Logger.LogWarning("[{Agent}] ({Thread}) runaway thinking past {N} tokens with no sentence end; forcing the stop.", Name, thread.Key, stepTokens);
                        string cut = "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n";
                        turn.Messages.Add(new { role = "assistant", content = cut });
                        turn.Messages.Add(new { role = "user", content = RUNAWAY_STEER_MESSAGE });
                        turn.ReasoningStartLen    = turn.ReasoningBuilder.Length;
                        turn.PendingThinkRedirect = null;
                        turn.ThinkingRedirect     = true;
                        return;
                    }
                }

                // Check for a pending redirect: fire it once we hit a sentence boundary.
                if (turn.PendingThinkRedirect is not null)
                {
                    bool atBoundary = thinkDelta.Contains('.') || thinkDelta.Contains('!') || thinkDelta.Contains('?') || thinkDelta.Contains('\n');
                    if (atBoundary)
                    {
                        string steerThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                            ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                            : "";
                        turn.Messages.Add(new { role = "assistant", content = steerThink });
                        turn.Messages.Add(new { role = "user", content = turn.PendingThinkRedirect });
                        turn.ReasoningStartLen = turn.ReasoningBuilder.Length;
                        turn.PendingThinkRedirect = null;
                        turn.ThinkingRedirect = true;
                    }
                }
                else
                {
                    string? agentThinkRedirect = OnThinkingDelta(thread, thinkDelta);
                    string? finalThinkRedirect = OnThinkingDeltaPipeline?.Invoke(thread, agentThinkRedirect ?? thinkDelta) ?? agentThinkRedirect;
                    if (finalThinkRedirect is not null)
                        turn.PendingThinkRedirect = finalThinkRedirect;  // buffer until sentence boundary
                }
            }
            return;
        }

        if (delta.TryGetProperty("tool_calls", out JsonElement toolCallsEl))
        {
            if (turn.ResponseBuilder.Length > 0)
            {
                string preText = turn.ResponseBuilder.ToString().TrimEnd();
                bool isLeakedToolCall = preText.Contains("<tool_call>") || preText.Contains("<function=")
                    || thread.tools.Keys.Any(k => preText.StartsWith(k, StringComparison.OrdinalIgnoreCase));
                if (!isLeakedToolCall && preText.Length > 0)
                {
                    turn.ContentBuilder.Append(preText + "\n");
                    turn.VisibleChars += preText.Length;
                    if (turn.OnTextDelta is not null)
                        turn.TextOnlyBuilder.Append(preText + "\n");
                    if (turn.LiveText is not null)
                    {
                        turn.Trace.Remove(turn.LiveText);
                        turn.LiveText = null;
                    }
                    turn.Trace.Add(new TraceStep { Kind = "text", Text = preText });
                    if (!SuppressLog) Shared.Logger.LogInformation("[{Agent}] ({Thread}) \"{Text}\"", Name, thread.Key, preText);
                }
                turn.ResponseBuilder.Clear();
                if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
            }

            // Emitting a tool call is thinking, not typing — the JSON never reaches the user.
            SetPhase(turn, ThreadPhase.Thinking);

            foreach (JsonElement tc in toolCallsEl.EnumerateArray())
            {
                int index = tc.GetProperty("index").GetInt32();

                if (tc.TryGetProperty("id", out JsonElement idEl))
                {
                    string id   = idEl.GetString() ?? string.Empty;
                    string name = tc.TryGetProperty("function", out JsonElement fn) && fn.TryGetProperty("name", out JsonElement nameEl)
                        ? nameEl.GetString() ?? string.Empty : string.Empty;
                    turn.PendingCalls[index] = (id, name, new StringBuilder());
                    turn.ConsecutiveFallbacks = 0;
                }

                // The tool name can arrive on the id chunk or on a later function-name chunk
                // (server-dependent), so resolve it from whichever we have and re-check every time.
                if (turn.PendingCalls.TryGetValue(index, out (string Id, string Name, StringBuilder Args) named))
                {
                    if (string.IsNullOrEmpty(named.Name)
                        && tc.TryGetProperty("function", out JsonElement lateFn)
                        && lateFn.TryGetProperty("name", out JsonElement lateName))
                    {
                        string resolved = lateName.GetString() ?? string.Empty;
                        if (resolved.Length > 0)
                            turn.PendingCalls[index] = (named.Id, resolved, named.Args);
                        named = turn.PendingCalls[index];
                    }
                }

                if (tc.TryGetProperty("function", out JsonElement funcEl) &&
                    funcEl.TryGetProperty("arguments", out JsonElement argsEl))
                {
                    string? argsDelta = argsEl.GetString();
                    if (!string.IsNullOrEmpty(argsDelta) && turn.PendingCalls.TryGetValue(index, out (string Id, string Name, StringBuilder Args) call))
                    {
                        call.Args.Append(argsDelta);

                        if (turn.RunawayCall is null && Runaway.IsToolLeak(call.Args.ToString()))
                        {
                            turn.RunawayCall = index;
                            Shared.Logger.LogWarning("[{Agent}] ({Thread}) native tool-call runaway ({Tool}, {Len} arg chars — text-format leak) — aborting generation and salvaging.", Name, thread.Key, call.Name, call.Args.Length);
                            return;
                        }

                        if (turn.EarlyAbort is null)
                        {
                            string partialArgs = call.Args.ToString();
                            string? abortMsg = null;
                            if (thread.tools.TryGetValue(call.Name, out (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) streamTool))
                                abortMsg = streamTool.StreamingPreCheck?.Invoke(partialArgs);
                            if (abortMsg is null)
                                abortMsg = OnToolStreaming(thread, turn.ToolTurn, call.Name, partialArgs);
                            if (abortMsg is null && OnToolStreamingPipeline is not null)
                                abortMsg = OnToolStreamingPipeline(thread, turn.ToolTurn, call.Name, partialArgs);
                            if (abortMsg is not null)
                                turn.EarlyAbort = (call.Id, call.Name, partialArgs, abortMsg);
                        }

                        if (thread.tools.TryGetValue(call.Name, out (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) liveTool) && liveTool.StreamingDisplay is not null)
                        {
                            string? newMarker = liveTool.StreamingDisplay(call.Args.ToString());
                            if (newMarker != null)
                            {
                                if (turn.StreamingMarkers.TryGetValue(index, out string? prevMarker))
                                {
                                    if (newMarker != prevMarker)
                                    {
                                        ReplaceInBuilder(turn.ContentBuilder, prevMarker, newMarker);
                                        turn.StreamingMarkers[index] = newMarker;
                                        if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
                                    }
                                }
                                else
                                {
                                    turn.ContentBuilder.Append(newMarker);
                                    turn.StreamingMarkers[index] = newMarker;
                                    if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
                                }
                            }
                        }

                        if (turn.EarlyAbort is not null || turn.RunawayCall is not null)
                            return;
                    }
                }
            }
            return;
        }

        if (!delta.TryGetProperty("content", out JsonElement contentEl))
            return;
        string? deltaText = contentEl.GetString();
        if (string.IsNullOrEmpty(deltaText))
            return;

        if (!turn.ResponseContentStarted)
        {
            // A user interjection ("stop and read this, then continue") takes priority over speech steering:
            // capture the reasoning so far as <think>, inject the message, and restart the step so Ari folds
            // it into the same chain of thought she was mid-way through.
            if (TakeInterjections(thread) is { } inj)
            {
                SplitResponse(turn, inj.User, inj.Raw, inj.Attachments, inj.ClientId);
                string capturedThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                    ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                    : "";
                turn.Messages.Add(new { role = "assistant", content = capturedThink });
                turn.Messages.Add(new { role = "user", content = inj.Model });
                turn.ReasoningStartLen = turn.ReasoningBuilder.Length;
                turn.SteeringRedirect  = true;
                Shared.Logger.LogInformation("[{Agent}] ({Thread}) folded in a user interjection mid-stream.", Name, thread.Key);
                return;
            }

            string? agentRedirect = OnStreamingDelta(thread, deltaText);
            string? finalRedirect = OnStreamingDeltaPipeline?.Invoke(thread, agentRedirect ?? deltaText) ?? agentRedirect;
            if (finalRedirect is not null)
            {
                string capturedThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                    ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                    : "";
                turn.Messages.Add(new { role = "assistant", content = capturedThink });
                turn.Messages.Add(new { role = "user", content = string.IsNullOrWhiteSpace(finalRedirect)
                    ? "[Keep thinking — the user is still speaking. Do not respond yet.]"
                    : $"[Keep thinking — the user is still speaking. Do not respond yet.]\nFurther transcript — {turn.Username}: {finalRedirect}" });
                turn.ReasoningStartLen = turn.ReasoningBuilder.Length;
                turn.SteeringRedirect  = true;
                return;
            }
        }
        // Reasoning is over and a real reply is beginning — any queued-but-undelivered think-budget
        // redirect has missed its window (it only fires on a sentence boundary inside the reasoning
        // stream) and is now moot. Drop it here, before it can survive to the step-end fallback flush
        // and discard a reply that's already committing.
        turn.PendingThinkRedirect = null;
        turn.ResponseContentStarted = true;
        deltaText = deltaText
            .Replace("<|think_off|>", "")
            .Replace("<|think_on|>",  "")
            .Replace("<|tool_code_start|>", "")
            .Replace("<|tool_code_end|>",   "")
            .Replace("<|tool_call|>",       "");
        if (string.IsNullOrEmpty(deltaText))
            return;

        turn.ResponseBuilder.Append(deltaText);
        // App markers (<!--ari-…-->) are written only by code when a tool really ran. One in the model's own words is an imitation that
        // would show the user an action that never happened: drop it.
        if (deltaText.Contains('>') && turn.ResponseBuilder.ToString() is var soFar && soFar.Contains("<!--ari-", StringComparison.Ordinal))
        {
            string clean = modelMarker.Replace(soFar, "");
            if (clean.Length != soFar.Length)
                turn.ResponseBuilder.Clear().Append(clean);
        }
        if (!turn.SpeakerPrefixChecked)
            StripLeadingSpeaker(turn);
        await ApplyPendingEdits(turn, thread, waitForAnimation: false);
        StartLiveReflect(turn, thread);
        if (thread.LiveCall is { } lc) lc.EstimatedOutputTokens = turn.ResponseBuilder.Length / CHARS_PER_TOKEN;

        // Reply budget, counted over visible prose only: reasoning, tool markers and diff payloads never draw from it.
        // Once spent it stops at the next sentence end (or well past the budget), so a reply is never cut mid-thought.
        if (turn.RespBudget > 0)
        {
            turn.ContentTokens = (turn.VisibleChars + turn.ResponseBuilder.Length) / CHARS_PER_TOKEN;
            if (turn.ContentTokens >= turn.RespBudget)
                turn.BudgetReached = true;
            if (turn.BudgetReached)
            {
                string trimmed = deltaText.TrimEnd();
                bool sentenceEnd = deltaText.EndsWith('\n') || trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?');
                if (sentenceEnd || turn.ContentTokens >= turn.RespBudget * BUDGET_GRACE)
                {
                    Shared.Logger.LogWarning("[{Agent}] ({Thread}) reply budget reached ({N}/{B} tokens) — ending generation.",
                        Name, thread.Key, turn.ContentTokens, turn.RespBudget);
                    turn.ReplyBudgetHit = true;
                }
            }
        }
        if (!turn.TextToolLeak && turn.PendingCalls.Count == 0 && turn.TextToolLeakRetries < 3
            && turn.ResponseBuilder.Length >= 3
            && (ToolCallParser.IsTextToolCall(turn.ResponseBuilder.ToString(), thread.tools.Keys) || bareCall.IsMatch(turn.ResponseBuilder.ToString().Trim())))
        {
            turn.TextToolLeak = true;
            return;
        }
        if (turn.OnDelta is not null || turn.OnTextDelta is not null)
        {
            const string ARI_PREFIX = "ARI: ";
            string accumulated = turn.ResponseBuilder.ToString();
            string visible = accumulated.Length < ARI_PREFIX.Length
                ? (accumulated.StartsWith(ARI_PREFIX[..accumulated.Length], StringComparison.OrdinalIgnoreCase) ? "" : accumulated)
                : (accumulated.StartsWith(ARI_PREFIX, StringComparison.OrdinalIgnoreCase) ? accumulated[ARI_PREFIX.Length..] : accumulated);
            if (turn.LiveText is null && visible.Trim().Length > 0) { turn.LiveText = new TraceStep { Kind = "text", Text = "" }; turn.Trace.Add(turn.LiveText); }
            if (turn.LiveText is not null)
                turn.LiveText.Text = visible;
            // Typing fires only here: the moment real response text is actually sent to the user.
            if (visible.Trim().Length > 0)
                SetPhase(turn, ThreadPhase.Typing);
            if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString() + visible);
            if (turn.OnTextDelta is not null && visible.Length > 0)
                await turn.OnTextDelta(turn.TextOnlyBuilder.ToString() + visible);
        }
    }

    /// <summary>Records the step the model just finished, before ProcessStep's recovery branches start
    /// rewriting the builders. Completion tokens and the clock buckets accumulate across a turn, so they
    /// are differenced here — a recorded step reports its own cost, and the file sums back to the turn.</summary>
    private static void RecordStepResponse(Turn turn)
    {
        if (turn.Rec is null)
            return;

        string? reasoning = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
            ? turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen)
            : null;

        SessionRecorder.Response(
            turn.Rec, turn.RecStep,
            turn.ResponseBuilder.Length > 0 ? turn.ResponseBuilder.ToString() : null,
            reasoning,
            turn.FinishReason,
            turn.PromptTokens,
            turn.PrefilledTokens,
            turn.CompletionTokens - turn.RecPrevCompletion,
            turn.Clock.Prefill  - turn.RecPrevPrefill,
            turn.Clock.Thinking - turn.RecPrevThinking,
            turn.Clock.Typing   - turn.RecPrevTyping,
            turn.PrefillTokPerSec,
            turn.PendingCalls.Values.Select(c => c.Name));

        turn.RecPrevCompletion = turn.CompletionTokens;
        turn.RecPrevPrefill    = turn.Clock.Prefill;
        turn.RecPrevThinking   = turn.Clock.Thinking;
        turn.RecPrevTyping     = turn.Clock.Typing;
    }

    private async Task ProcessStep(Turn turn)
    {
        Thread thread = turn.Thread;

        RecordStepResponse(turn);

        if (turn.ReasoningBuilder.Length > turn.ReasoningStartLen)
        {
            if (turn.LiveReasoning is null) { turn.LiveReasoning = new TraceStep { Kind = "reasoning" }; turn.Trace.Add(turn.LiveReasoning); }
            turn.LiveReasoning.Text = turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen);
        }
        if (turn.LiveText is not null)
        {
            turn.Trace.Remove(turn.LiveText);
            turn.LiveText = null;
        }

        // Reinject reasoning as <think> into the assistant turn so the next step doesn't re-derive it.
        string stepThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
            ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).Trim() + "\n</think>\n"
            : "";

        if (LogReasoning && turn.ReasoningBuilder.Length > turn.ReasoningStartLen)
        {
            try
            {
                string rf = Path.Combine(Paths.Logs, $"reasoning-{Name}.log");
                File.AppendAllText(rf,
                    $"\n===== [{DateTime.Now:HH:mm:ss}] {thread.Key} =====\n"
                    + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).Trim()
                    + "\n");
            }
            catch { /* tracing must never break a turn */ }
        }

        if (!SuppressLog)
        {
            int doneArgChars = 0;
            List<string> doneNames    = new List<string>();
            foreach ((string Id, string Name, StringBuilder Args) call in turn.PendingCalls.Values)
            {
                doneArgChars += call.Args.Length;
                doneNames.Add(call.Name);
            }
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) ← stream done: finish={FR}, completion_tokens={CT}, reasoning_chars={RC}, {PC} native call(s) [{Names}], {CC} content chars, {AC} arg chars",
                Name, thread.Key, turn.FinishReason ?? "null", turn.CompletionTokens, turn.ReasoningChars, turn.PendingCalls.Count,
                string.Join(",", doneNames), turn.ResponseBuilder.Length, doneArgChars);
            if (turn.ResponseBuilder.Length > 0)
            {
                string snip = turn.ResponseBuilder.ToString();
                Shared.Logger.LogInformation("[{Agent}] ({Thread}) ← content: {Snip}",
                    Name, thread.Key, (snip.Length > 400 ? snip[..400] + "…" : snip).Replace("\n", "\\n"));
            }
        }

        turn.LastStepToolOnly = turn.ResponseBuilder.Length == 0 && turn.PendingCalls.Count > 0;

        if (turn.ContentRunaway)
        {
            turn.ResponseBuilder.Clear();
            turn.ContentBuilder.Append("\n\n_Stopped — the model's output ran away repeating characters._");
            if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
            turn.IsStreaming = false;
            return;
        }

        // The reply spent its whole budget. Unlike a runaway this is a legitimate answer that simply ran
        // long, so everything written is kept and the turn ends here — no tool round-trip, no retry.
        if (turn.ReplyBudgetHit)
        {
            if (turn.BudgetContinues < MAX_BUDGET_CONTINUES && turn.ResponseBuilder.Length > 0)
            {
                // Backstop: a long answer is not cut off. What was written is kept, and the model is asked to carry on.
                string written = turn.ResponseBuilder.ToString().TrimEnd();
                turn.ContentBuilder.Append(written + "\n\n");
                if (turn.OnTextDelta is not null)
                    turn.TextOnlyBuilder.Append(written + "\n\n");
                if (turn.LiveText is not null)
                {
                    turn.Trace.Remove(turn.LiveText);
                    turn.LiveText = null;
                }
                turn.Trace.Add(new TraceStep { Kind = "text", Text = written });
                turn.ResponseBuilder.Clear();
                turn.VisibleChars   = 0;
                turn.BudgetReached  = false;
                turn.BudgetContinues++;
                turn.Messages.Add(new { role = "assistant", content = written });
                turn.Messages.Add(new { role = "user", content = "[Continue exactly where you left off. Do not repeat anything or start over.]" });
                Shared.Logger.LogInformation("[{Agent}] ({Thread}) reply budget spent — continuing ({N}/{M}).", Name, thread.Key, turn.BudgetContinues, MAX_BUDGET_CONTINUES);
                if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
                return;
            }
            turn.FinishReason = "length";
            turn.IsStreaming  = false;
            return;
        }

        if (turn.SteeringRedirect)
        {
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) streaming delta hook: redirected to continue thinking.", Name, thread.Key);
            return;
        }

        // Flush a buffered think-redirect that never hit a sentence boundary (e.g. stream ended mid-thought).
        if (turn.PendingThinkRedirect is not null)
        {
            string flushThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                : "";
            turn.Messages.Add(new { role = "assistant", content = flushThink });
            turn.Messages.Add(new { role = "user", content = turn.PendingThinkRedirect });
            turn.ReasoningStartLen = turn.ReasoningBuilder.Length;
            turn.PendingThinkRedirect = null;
            turn.ThinkingRedirect = true;
        }

        if (turn.ThinkingRedirect)
        {
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) thinking delta hook: interrupted reasoning with redirect.", Name, thread.Key);
            return;
        }

        if (turn.TextToolLeak)
        {
            turn.TextToolLeakRetries++;
            Shared.Logger.LogWarning("[{Agent}] ({Thread}) text-format tool call detected (retry {N}/3) — steering model to emit natively.", Name, thread.Key, turn.TextToolLeakRetries);
            turn.ResponseBuilder.Clear();
            turn.Messages.Add(new { role = "assistant", content = "" });
            turn.Messages.Add(new { role = "user",      content = "[System] You wrote a tool call as plain text. Never output tool names or <tool_call> XML in prose — use the native function-call API." });
            return;
        }

        if (turn.EarlyAbort is not null)
        {
            (string aId, string aName, string aArgs, string aErr) = turn.EarlyAbort.Value;
            string? aPath    = ToolCallParser.TryExtractJsonString(aArgs, "path");
            string  safeArgs = JsonSerializer.Serialize(new { path = aPath ?? "" });

            if (turn.ResponseBuilder.Length > 0)
            {
                string preText = turn.ResponseBuilder.ToString().TrimEnd();
                if (preText.Length > 0)
                {
                    turn.ContentBuilder.Append(preText + "\n");
                    turn.VisibleChars += preText.Length;
                }
            }

            turn.Messages.Add(new { role = "assistant", tool_calls = new[]
                { new { id = aId, type = "function", function = new { name = aName, arguments = safeArgs } } } });
            turn.Messages.Add(new { role = "tool", tool_call_id = aId, name = aName, content = aErr });
            if (thread.liveCallInfo is { } lcAbort) lcAbort.EstimatedInputTokens += aErr.Length / CHARS_PER_TOKEN;

            string aLabel = aPath is not null ? Path.GetFileName(aPath.Trim('"', '\'', ' ', '\\')) : "";
            turn.ContentBuilder.Append($"<!--ari-tool-error:{aName}:{aLabel}:{ToolCallParser.EscapeLabel(aErr)}-->");
            if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());

            turn.ToolCallCount++;
            Degrade(turn);
            return;
        }

        if (turn.PendingCalls.Count == 0 && turn.ResponseBuilder.Length > 0)
        {
            string rawResponse = turn.ResponseBuilder.ToString();
            if (rawResponse.Contains("<|tool_code_start|>") || rawResponse.Contains("<|tool_call|>"))
            {
                turn.ConsecutiveFallbacks++;
                Degrade(turn);
                if (turn.ConsecutiveFallbacks > 3)
                    throw new LlmRequestFailedException($"Model stuck in tool_code_start fallback loop ({turn.ConsecutiveFallbacks} consecutive) — aborting.");
                Shared.Logger.LogWarning("[{Agent}] ({Thread}) model used <|tool_code_start|> format — cannot parse, injecting correction.", Name, thread.Key);
                turn.Messages.Add(new { role = "assistant", content = rawResponse.Replace("<|tool_code_start|>", "").Replace("<|tool_code_end|>", "").Replace("<|tool_call|>", "").Trim() });
                turn.Messages.Add(new { role = "user", content = "[System: Your last response contained tool call markers (<|tool_code_start|> or <|tool_call|>) with no parseable arguments. Do not use these markers. Issue tool calls using only the proper JSON function-call format.]" });
                turn.ResponseBuilder.Clear();
                return;
            }
        }

        if (turn.PendingCalls.Count > 0 && (turn.FinishReason == "tool_calls" || turn.FinishReason == "stop" || turn.FinishReason == null))
        {
            // Sanitise args before execution — repair malformed JSON, strip think leaks, salvage runaway args.
            foreach (int key in turn.PendingCalls.Keys)
            {
                (string id, string name, StringBuilder args) = turn.PendingCalls[key];
                string original = args.ToString();
                string raw      = original;
                if (Runaway.IsToolLeak(raw))
                {
                    raw = ToolCallParser.SalvageNativeArgs(raw);
                    Shared.Logger.LogInformation("[{Agent}] ({Thread}) salvaged runaway args for '{Tool}' → {Args}", Name, thread.Key, name, raw);
                }
                string stripped = ToolCallParser.StripThinkLeaks(raw);
                string repaired = ToolCallParser.RepairArgs(stripped);
                if (stripped != raw)  Shared.Logger.LogWarning("[{Agent}] ({Thread}) Stripped <think> leakage from args for tool '{Tool}'.", Name, thread.Key, name);
                if (repaired != stripped) Shared.Logger.LogWarning("[{Agent}] ({Thread}) Repaired malformed JSON args for tool '{Tool}'.", Name, thread.Key, name);
                if (repaired != original)
                    turn.PendingCalls[key] = (id, name, new StringBuilder(repaired));
            }

            turn.ToolCallCount += turn.PendingCalls.Count;

            List<KeyValuePair<int, (string Id, string Name, StringBuilder Args)>> orderedCalls = new List<KeyValuePair<int, (string Id, string Name, StringBuilder Args)>>(turn.PendingCalls);
            orderedCalls.Sort((a, b) => a.Key.CompareTo(b.Key));

            List<object> toolCallList = new List<object>();
            foreach (KeyValuePair<int, (string Id, string Name, StringBuilder Args)> kv in orderedCalls)
            {
                string args = ToolCallParser.TrimArgs(kv.Value.Name, kv.Value.Args.ToString());
                toolCallList.Add(new { id = kv.Value.Id, type = "function", function = new { name = kv.Value.Name, arguments = args } });
            }

            if (stepThink.Length > 0)
                turn.Messages.Add(new { role = "assistant", content = stepThink, tool_calls = toolCallList });
            else
                turn.Messages.Add(new { role = "assistant", tool_calls = toolCallList });

            return;
        }
    /// ##########################


        /// ##########################
        ///     No tool calls — check for step injection, nudges, or turn end
        /// ##########################
        {
            string stepText = turn.ResponseBuilder.ToString();
            bool hadTools   = turn.PendingCalls.Count > 0;
            string? stepInjection = OnStepComplete(thread, stepText, hadTools);
            if (stepInjection is null && OnStepCompletePipeline is not null)
                stepInjection = OnStepCompletePipeline(thread, stepText, hadTools);
            if (stepInjection is not null)
            {
                string stepRole = UseSystemContinuation ? "system" : "user";
                turn.Messages.Add(new { role = stepRole, content = stepInjection });
                turn.ResponseBuilder.Clear();
                return;
            }
        }

        bool toolsStillAvailable = !ToolsCancelled(turn.ToolTurn) && !(MaxToolCalls > 0 && turn.ToolCallCount >= MaxToolCalls);
        if (turn.PendingCalls.Count == 0 && toolsStillAvailable && turn.ContinueNudges < 2)
        {
            string? nudge = NeedsNudge(thread, turn.ResponseBuilder.ToString(), turn.ReasoningBuilder, turn.ReasoningStartLen);
            if (nudge is not null)
            {
                string? finalNudge = OnNudge(thread, nudge);
                if (finalNudge is null && OnNudgePipeline is not null)
                    finalNudge = OnNudgePipeline(thread, nudge);
                else if (finalNudge is not null && OnNudgePipeline is not null)
                    finalNudge = OnNudgePipeline(thread, finalNudge) ?? finalNudge;
                if (finalNudge is not null)
                {
                    turn.ContinueNudges++;
                    turn.Messages.Add(new { role = "user", content = finalNudge });
                    turn.ResponseBuilder.Clear();
                    return;
                }
            }
        }

        // An empty reply is a slip, not an answer: ask once more before the turn fails (the user otherwise gets nothing and asks again).
        if (!thread.Internal && string.IsNullOrWhiteSpace(turn.ResponseBuilder.ToString()) && turn.PendingCalls.Count == 0 && !turn.EmptyRetried && !turn.Ct.IsCancellationRequested)
        {
            turn.EmptyRetried = true;
            Shared.Logger.LogWarning("[{Agent}] ({Thread}) empty reply — asking once more.", Name, thread.Key);
            turn.Messages.Add(new { role = "user", content = "[System] Your last reply was empty. Answer the user's message now." });
            return;
        }

        turn.IsStreaming = false;
        /// ##########################
    }

    /// <summary>Turns a tool's <see cref="ToolResult"/> into the text that flows through the rest of the
    /// tool loop (trace, recording, dedup, the role="tool" message). Text passes straight through. An image
    /// can only reach the model as an image_url content-part on a following user message, which a tool-role
    /// result can't carry — so when vision is off (the default) the router renders the image back to a text
    /// stand-in here. Staging the bytes for a vision-enabled turn is wired in the message builder.</summary>
    private string ResolveToolResult(Turn turn, ToolResult result)
    {
        if (result.Kind == ToolResult.ContentKind.Text)
            return result.Text;

        if (result.Kind == ToolResult.ContentKind.Wake)
        {
            if (this is Dreamer dreamer)
                dreamer.RecordWake(result);
            return "[wake requested]";
        }

        turn.PendingImages.Add(result);
        string note = result.VisionNote.Length > 0 ? $" {result.VisionNote}" : "";
        return $"[image: {result.Bytes.Length} bytes, {result.MediaType} — provided to the vision model below]{note}";
    }

    /// <summary>The conversation the running tool belongs to (for a tool that must remember where it was asked, such as a reminder).</summary>
    internal static readonly AsyncLocal<string?> CurrentThreadKey = new();

    private async Task ExecuteTools(Turn turn)
    {
        Thread thread = turn.Thread;
        CurrentThreadKey.Value = thread.Internal ? null : thread.Key;

        OnBatchStart(turn.ToolTurn);

        HashSet<string> readOnlyTools = new(StringComparer.OrdinalIgnoreCase)
            { "read_file", "search_files", "list_directory", "find_files", "search_brain" };
        Dictionary<int, Task<ToolResult>> prelaunched = new();
        if (turn.PendingCalls.Count > 1)
            foreach ((int idx, (string Id, string Name, StringBuilder Args) c) in turn.PendingCalls)
                if (readOnlyTools.Contains(c.Name) && thread.tools.TryGetValue(c.Name, out (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) roTool))
                    prelaunched[idx] = roTool.Execute(c.Args.ToString());

        bool productiveBatch   = false;
        bool batchRevealedCard = false;
        HashSet<string> editedThisBatch = new(StringComparer.OrdinalIgnoreCase);
        turn.ReadingWebResults = turn.PendingCalls.Values.Any(c => WebRoles.IsWeb(c.Name));

        foreach ((int callIndex, (string Id, string Name, StringBuilder Args) call) in turn.PendingCalls)
        {
            string argsJson = call.Args.ToString();
            string result;

            turn.Trace.Add(new TraceStep { Kind = "tool_call", Name = call.Name, Args = argsJson });
            if (this is Dreamer dreaming)
                dreaming.NoteToolCall(call.Name);
            SessionRecorder.ToolCall(turn.Rec, turn.RecStep, call.Id, call.Name, argsJson);

            string? guard = null;
            bool toolFound = thread.tools.TryGetValue(call.Name, out (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) tool);
            if (toolFound && !MayUse(thread, call.Name))
                guard = $"{call.Name} isn't available to this agent: it can only use tools that read, not change anything.";
            if (guard is null && toolFound)
                guard = tool.PreCheck?.Invoke(argsJson);
            if (guard is null)
                guard = OnToolCall(thread, turn.ToolTurn, call.Name, call.Id, argsJson);
            if (guard is null && OnToolCallPipeline is not null)
                guard = OnToolCallPipeline(thread, call.Name, argsJson);
            if (guard is null && toolFound)
                guard = TurnLimits.Check(turn.CallCounts, call.Name, argsJson);

            if (guard is not null)
            {
                result = guard;
            }
            else if (toolFound)
            {
                string? activeMarker = null;
                if (turn.StreamingMarkers.TryGetValue(callIndex, out string? prevStreamMarker))
                    activeMarker = prevStreamMarker;
                else if (tool.Display is not null)
                {
                    // Flush deferred read/preview card flips together with the new card in one delta frame.
                    // Guarded/deduped calls skip this branch entirely, so no flip fires without a real card.
                    if (!batchRevealedCard)
                    {
                        batchRevealedCard = true;
                        FlushPrefillFlips(turn);
                    }
                    activeMarker = tool.Display(argsJson);
                    turn.ContentBuilder.Append(activeMarker);
                    if (turn.OnDelta is not null)
                    {
                        string payload = turn.ContentBuilder.ToString();
                        Shared.Logger.LogInformation("[{Agent}] ({Thread}) reveal-send len={Len} tail={Tail}",
                            Name, thread.Key, payload.Length, payload.Length > 400 ? payload[^400..] : payload);
                        await turn.OnDelta(payload);
                    }
                }

                thread.ToolDisplaySink = async chunk =>
                {
                    turn.ContentBuilder.Append(chunk);
                    if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
                };

                SetPhase(turn, ToolPhase(call.Name, argsJson));
                try
                {
                    ToolResult toolResult = prelaunched.TryGetValue(callIndex, out Task<ToolResult>? pre)
                        ? await pre
                        : await tool.Execute(argsJson);
                    if (tool.PostRun is not null)
                        toolResult = tool.PostRun(argsJson, toolResult);
                    result = ResolveToolResult(turn, toolResult);
                    result = CapToolResult(thread, call.Name, argsJson, result);
                }
                finally
                {
                    thread.ToolDisplaySink = null;
                }

                // Collect web sources for DTI display.
                if (WebRoles.IsWeb(call.Name))
                {
                    string? sourceUrl = null;
                    string? sourceContent = null;
                    if (WebRoles.IsRead(call.Name))
                    {
                        try
                        {
                            using JsonDocument fetchArgsDoc = JsonDocument.Parse(argsJson.Length > 0 ? argsJson : "{}");
                            sourceUrl = fetchArgsDoc.RootElement.TryGetProperty("url", out JsonElement urlProp) ? urlProp.GetString() : null;
                            sourceContent = result;
                        }
                        catch (Exception ex) { Shared.Logger.LogDebug("[{Agent}] Could not parse fetch_page args for web source: {Error}", Name, ex.Message); }
                    }
                    else
                    {
                        try
                        {
                            using JsonDocument searchArgsDoc = JsonDocument.Parse(argsJson.Length > 0 ? argsJson : "{}");
                            string? searchQuery = searchArgsDoc.RootElement.TryGetProperty("query", out JsonElement queryProp) ? queryProp.GetString() : null;
                            if (searchQuery is not null) sourceUrl = $"search: {searchQuery}";
                        }
                        catch (Exception ex) { Shared.Logger.LogDebug("[{Agent}] Could not parse {Tool} args for web source: {Error}", Name, call.Name, ex.Message); }

                        // Only count searches that returned something — empty or irrelevant results don't burn the budget.
                        if (!result.StartsWith(WebRoles.NO_RELEVANT_PREFIX, StringComparison.Ordinal)
                            && !result.StartsWith("Search unavailable", StringComparison.Ordinal)
                            && !result.StartsWith("No results", StringComparison.Ordinal))
                            turn.ProductiveSearches++;
                        else
                            Shared.Logger.LogInformation("[{Agent}] ({Thread}) search returned nothing usable — not counted against the search budget.", Name, thread.Key);
                    }
                    if (sourceUrl is not null)
                    {
                        turn.AriResponse.WebSources ??= new();
                        if (!turn.AriResponse.WebSources.Any(s => s.Url == sourceUrl))
                            turn.AriResponse.WebSources.Add(new WebSource { Url = sourceUrl, Content = sourceContent });
                    }
                }

                result = OnToolResult(thread, turn.ToolTurn, call.Name, argsJson, result);
                if (OnToolResultPipeline is not null)
                    result = OnToolResultPipeline(thread, call.Name, result);

                // read_file auto-diverted to preview: relabel card and defer flip until next prefill.
                if (activeMarker is not null && call.Name == "read_file" && result.StartsWith("[preview:", StringComparison.Ordinal))
                {
                    string pf = "";
                    try { using JsonDocument pvd = JsonDocument.Parse(argsJson); pf = Path.GetFileName((pvd.RootElement.TryGetProperty("path", out JsonElement ppe) ? ppe.GetString() : null)?.Trim('"', '\'', ' ') ?? ""); }
                    catch { /* ignore */ }
                    string pfEsc     = pf.Replace("--", "&#45;&#45;");
                    string startPrev = $"<!--ari-tool-start:preview_file:{pfEsc}-->";
                    string donePrev  = $"<!--ari-tool-done:preview_file:{pfEsc}-->";
                    ReplaceInBuilder(turn.ContentBuilder, activeMarker, startPrev);
                    if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
                    Shared.Logger.LogInformation("[{Agent}] ({Thread}) defer-prefill-flip (auto-divert): {Done}", Name, thread.Key, donePrev);
                    turn.PendingPrefillFlips.Add((startPrev, donePrev));
                    activeMarker = null;
                }

                if (activeMarker is not null && !ToolCallParser.IsError(result))
                {
                    Card? doneCard = null;
                    foreach (object block in ContentBlock.Parse(activeMarker))
                    {
                        if (block is Card c)
                        {
                            doneCard = c;
                            break;
                        }
                    }
                    if (doneCard is not null)
                    {
                        doneCard.Flip(result);
                        string done = doneCard.Render();
                        if (!string.Equals(done, activeMarker, StringComparison.Ordinal))
                        {
                            if (call.Name is "read_file" or "preview_file")
                            {
                                Shared.Logger.LogInformation("[{Agent}] ({Thread}) defer-prefill-flip: {Done}", Name, thread.Key, done);
                                turn.PendingPrefillFlips.Add((activeMarker, done));
                            }
                            else
                            {
                                ReplaceInBuilder(turn.ContentBuilder, activeMarker, done);
                                if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
                            }
                        }
                    }
                }

                // File mutations are logged with their result so a refused/ineffective edit is diagnosable from the log.
                if (call.Name is "edit_file" or "edit_files" or "write_file" && !ToolCallParser.IsError(result))
                    Shared.Logger.LogInformation("[{Agent}] ({Thread}) Tool '{Tool}' result: {Result}", Name, thread.Key, call.Name,
                        result.Length > 160 ? result[..160] + "…" : result);
                if (ToolCallParser.IsError(result))
                    Shared.Logger.LogError("[{Agent}] ({Thread}) Tool '{Tool}' failed: {Error}", Name, thread.Key, call.Name, result);
                else if (tool.DisplayAfter is not null)
                {
                    turn.ContentBuilder.Append(tool.DisplayAfter(argsJson));
                    if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
                }
            }
            else
            {
                result = $"[Error: tool '{call.Name}' is not registered]";
                Shared.Logger.LogError("[{Agent}] ({Thread}) Model called unknown tool '{Tool}'", Name, thread.Key, call.Name);
            }

            if (call.Name == "plan_proposed")
            {
                string planText = (ToolCallParser.TryExtractJsonString(argsJson, "payload") ?? "").Trim();
                if (planText.Length > 0)
                    turn.ContentBuilder.Append("\n\n" + planText + "\n");
                turn.ContentBuilder.Append("<!--ari-plan-proposed-->");
                productiveBatch = true;
                if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
            }
            else if (call.Name == "replan")
            {
                turn.ContentBuilder.Append("<!--ari-tool-mode:replan:Returning to planning-->");
                productiveBatch = true;
                if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
            }
            else if (call.Name == "start_build")
            {
                // Its result is a "[System: building now…]" steer, which the branch below would render as a tool error.
                turn.ContentBuilder.Append("<!--ari-tool-mode:start_build:Building directly-->");
                if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
            }
            // A "[System: …]" result is an instruction to the model (a pipeline switch, a mode change), never an error, and never shown to
            // the user: only real tool errors get an error card.
            else if (!result.StartsWith("[System:", StringComparison.Ordinal) && ToolCallParser.IsError(result))
            {
                string label = "";
                try
                {
                    using JsonDocument lDoc = JsonDocument.Parse(argsJson);
                    string lp = lDoc.RootElement.TryGetProperty("path",    out JsonElement lpe)  ? lpe.GetString()  ?? "" :
                                lDoc.RootElement.TryGetProperty("pattern", out JsonElement lpte) ? lpte.GetString() ?? "" : "";
                    label = Path.GetFileName(lp.Trim('"', '\'', ' ', '\\'));
                }
                catch { /* ignore */ }
                turn.ContentBuilder.Append($"<!--ari-tool-error:{call.Name}:{label}:{ToolCallParser.EscapeLabel(result)}-->");
                if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
            }

            if (call.Name is "edit_file" or "edit_files" or "write_file" && !ToolCallParser.IsError(result) && !result.StartsWith("No change", StringComparison.Ordinal))
                foreach (string p in EditedPaths(argsJson)) editedThisBatch.Add(p);

            turn.Trace.Add(new TraceStep { Kind = "tool_result", Name = call.Name, Text = result });
            SessionRecorder.ToolResult(turn.Rec, turn.RecStep, call.Id, call.Name, result);
            // Guard nags and errors don't count as progress — only real content/mutations do.
            if (!result.StartsWith("[System:", StringComparison.OrdinalIgnoreCase) && !ToolCallParser.IsError(result))
                productiveBatch = true;

            int addedIndex = turn.Messages.Count;
            turn.Messages.Add(new { role = "tool", tool_call_id = call.Id, name = call.Name, content = result });
            // Capture the path for read_file/preview_file — if this output later gets stubbed by compaction,
            // we need to clear the file's read-dedup ledger so the model can re-read it without being blocked.
            string? readPath = null;
            if (call.Name is "read_file" or "preview_file")
            {
                try
                {
                    using JsonDocument pDoc = JsonDocument.Parse(argsJson);
                    if (pDoc.RootElement.TryGetProperty("path", out JsonElement pe))
                        readPath = pe.GetString();
                }
                catch { /* ignore — dedup exemption just won't fire for this call */ }
            }
            turn.ToolResultSlots.Add((addedIndex, call.Id, call.Name, readPath));
            if (thread.liveCallInfo is { } lc) lc.EstimatedInputTokens += result.Length / CHARS_PER_TOKEN;
            OnToolAdded(turn.ToolTurn, turn.Messages, call.Name, call.Id, argsJson, result, addedIndex);
        }

        turn.ContentBuilder.Append("<!--ari-batch-end-->");
        if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());

        /// ##########################
        ///     Image flush
        /// ##########################
        // A role="tool" result can't carry an image, so any image the model read this batch was staged as
        // bytes (ResolveToolResult) and its tool result was a text stand-in. Hand the bytes over now as
        // image_url parts on a user message — the same shape a user-attached image takes — so the vision
        // model actually sees them. The bytes are base64'd inline and never written to disk.
        if (turn.PendingImages.Count > 0)
        {
            List<object> parts = new() { new { type = "text", text = "Here is the image you just read:" } };
            foreach (ToolResult img in turn.PendingImages)
                parts.Add(new { type = "image_url", image_url = new { url = $"data:{img.MediaType};base64,{Convert.ToBase64String(img.Bytes)}" } });
            turn.Messages.Add(new { role = "user", content = (object)parts });
            turn.PendingImages.Clear();
        }
        /// ##########################


        /// ##########################
        ///     Check what she just changed
        /// ##########################
        // In a bound project (not a scratchpad or the Brain), the changed files are compiled/parsed the quick way and any errors are
        // handed back now, so she fixes them rather than assuming the edit was right.
        if (editedThisBatch.Count > 0 && thread.FilesystemRoot is { } editRoot && !thread.IsBrainVault
            && !editRoot.StartsWith(Paths.ServerDir("Scratchpad"), StringComparison.OrdinalIgnoreCase))
        {
            foreach (string p in editedThisBatch) thread.TouchedFiles.Add(p);
            List<string> abs = editedThisBatch.Select(p => Path.GetFullPath(Path.Combine(editRoot, p)))
                                              .Where(p => p.StartsWith(editRoot, StringComparison.OrdinalIgnoreCase)).ToList();
            try
            {
                if (await EditChecks.Run(abs, editRoot, thread.Ct) is { } found)
                {
                    turn.Messages.Add(new { role = "user", content = found });
                    Shared.Logger.LogInformation("[{Agent}] ({Thread}) edit check: {Found}", Name, thread.Key, found.Length > 200 ? found[..200] + "…" : found);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Shared.Logger.LogDebug("[{Agent}] edit check failed: {Err}", Name, ex.Message); }
        }
        /// ##########################


        /// ##########################
        ///     Research confidence gate
        /// ##########################
        // Searching is kept tight because that is what gets rate limited and what she spirals on.
        // Reading is left generous because that is how answers actually get built.
        int readsThisBatch = turn.PendingCalls.Values.Count(c => WebRoles.IsRead(c.Name));
        turn.PagesRead += readsThisBatch;

        if (!turn.SearchBlocked && turn.ProductiveSearches >= ResearchGate.SEARCH_HARD_LIMIT)
        {
            turn.SearchBlocked = true;
            turn.Messages.Add(new { role = "user", content =
                $"[Research gate — {turn.ProductiveSearches} searches done] Searching is now unavailable for the rest of this turn. " +
                "You may still read pages you have already found. Answer from what you have gathered; say plainly which parts " +
                "you could not confirm rather than apologising or padding. Writing to the user ends the turn, so give the " +
                "whole answer now — do not stall for time or promise to finish later, because there is no later." });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) search hard gate fired ({N} productive searches) — web search withdrawn.",
                Name, thread.Key, turn.ProductiveSearches);
        }
        else if (!turn.SearchBlocked && turn.ProductiveSearches >= ResearchGate.SEARCH_SOFT_LIMIT && !turn.SearchSoftGateFired)
        {
            turn.SearchSoftGateFired = true;
            turn.Messages.Add(new { role = "user", content =
                $"[Research gate — {turn.ProductiveSearches} searches done] Stop searching and start reading. If a result looks " +
                "right, open it with fetch_page rather than searching again — you have plenty of reads left. " +
                "Keep searching only if a specific fact is still missing; if you already have enough to answer, answer now." });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) search soft gate fired ({N} productive searches).", Name, thread.Key, turn.ProductiveSearches);
        }

        if (!turn.ReadBlocked && turn.PagesRead >= ResearchGate.READ_LIMIT)
        {
            turn.ReadBlocked = true;
            turn.Messages.Add(new { role = "user", content =
                $"[Research gate — {turn.PagesRead} pages read] You have read enough. Write your full answer from what you have — " +
                "writing to the user ends the turn, so a holding message loses everything you just gathered." });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) read gate fired ({N} pages) — fetch_page withdrawn.", Name, thread.Key, turn.PagesRead);
        }

        if (thread.EndTurnNow)
        {
            thread.EndTurnNow = false;
            turn.IsStreaming = false;
            return;
        }

        if (ShouldBreak(thread, turn.ToolTurn, productiveBatch))
        {
            turn.ContentBuilder.Append("\n\n_Stopped — repeated tool calls were not making progress._");
            if (turn.OnDelta is not null) await turn.OnDelta(turn.ContentBuilder.ToString());
            turn.IsStreaming = false;
        }
        /// ##########################
    }

    /// <summary>The file paths an edit_file / write_file / edit_files call names.</summary>
    private static IEnumerable<string> EditedPaths(string argsJson)
    {
        List<string> paths = new();
        try
        {
            using JsonDocument d = JsonDocument.Parse(argsJson);
            if (d.RootElement.TryGetProperty("path", out JsonElement p) && p.GetString() is { Length: > 0 } one) paths.Add(one.Trim('"', '\'', ' '));
            if (d.RootElement.TryGetProperty("files", out JsonElement fs) && fs.ValueKind == JsonValueKind.Array)
                foreach (JsonElement f in fs.EnumerateArray())
                    if (f.ValueKind == JsonValueKind.Object && f.TryGetProperty("path", out JsonElement fp) && fp.GetString() is { Length: > 0 } each) paths.Add(each.Trim('"', '\'', ' '));
        }
        catch { }
        return paths;
    }

    private void Degrade(Turn turn)
    {
        if (++turn.DegradeEvents >= MAX_DEGRADE_EVENTS)
            throw new LlmRequestFailedException(
                $"Tool-call formatting failed {turn.DegradeEvents} times this turn — stopping to avoid a spiral. Any changes already applied are kept.");
    }

    private bool FlushPrefillFlips(Turn turn,
        [System.Runtime.CompilerServices.CallerMemberName] string _ = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0)
    {
        if (turn.PendingPrefillFlips.Count == 0)
            return false;
        List<string> flipDones = new List<string>();
        foreach ((string Active, string Done) flip in turn.PendingPrefillFlips) flipDones.Add(flip.Done);
        Shared.Logger.LogInformation("[{Agent}] ({Thread}) flush-prefill-flips @L{Line}: {Count} card(s) — {Cards}",
            Name, turn.Thread.Key, callerLine, turn.PendingPrefillFlips.Count, string.Join(", ", flipDones));
        foreach ((string active, string done) in turn.PendingPrefillFlips)
            ReplaceInBuilder(turn.ContentBuilder, active, done);
        turn.PendingPrefillFlips.Clear();
        return true;
    }

    /// ##########################
    ///     Extracted send phases
    /// ##########################
    private List<Attachment> PrepareUserTurn(
        Thread thread, string prompt, PromptOptions opts)
    {
        thread.LastMessageAt = DateTime.UtcNow;
        thread.OnUserSend();

        if (thread.ariRepliedAt != DateTime.MinValue)
        {
            int sampleWindow = MemoryLimit > 0 ? MemoryLimit : AVERAGE_RESPONSE_WINDOW;
            thread.responseSamples.Add(DateTime.UtcNow - thread.ariRepliedAt);
            if (thread.responseSamples.Count > sampleWindow)
                thread.responseSamples.RemoveAt(0);
            thread.ariRepliedAt = DateTime.MinValue;
        }

        List<Attachment> msgAtts;
        if (opts.UserMessagePreadded)
        {
            Prompt? lastMsg = null;
            foreach (object item in thread.History)
            {
                if (item is Prompt p)
                    lastMsg = p;
            }
            msgAtts = lastMsg?.Attachments?.ToList() ?? new();
        }
        else
        {
            msgAtts = thread.SnapshotMessageAttachments(fromHistory: false);
        }

        if (!opts.UserMessagePreadded)
        {
            thread.History.Add(new Prompt
            {
                AuthorName  = opts.Username,
                Text        = prompt,
                Timestamp   = DateTime.Now,
                Attachments = msgAtts.Count > 0 ? msgAtts.ToList() : null,
                IsVisible   = !opts.ChatHidden
            });
            thread.RaiseUpdated();
        }

        return msgAtts;
    }

    private const string BLOCK_RULE = "--------------------------------";

    /// <summary>One tool result may take at most this share of the slot's context; the rest is the prompt, history and reply.</summary>
    private const double TOOL_RESULT_SHARE = 0.25;
    private const int    TOOL_RESULT_MIN_TOK  = 2000;    // even a tiny slot shows this much

    /// <summary>The blanket guard: no single tool result can flood the context. Over the cap, the model gets the start
    /// of the result plus the tool's own advice on asking for less (<see cref="Tool.TooLarge"/>).</summary>
    private string CapToolResult(Thread thread, string name, string argsJson, string result)
    {
        int ctx = BudgetContext > 0 ? BudgetContext : 32768;
        int capTokens = Math.Max(TOOL_RESULT_MIN_TOK, (int)(ctx * TOOL_RESULT_SHARE));
        int capChars  = capTokens * CHARS_PER_TOKEN;
        if (result.Length <= capChars)
            return result;

        var size = new ToolSize(result.Length, result.Count(c => c == '\n') + 1, result.Length / CHARS_PER_TOKEN);
        string advice;
        try { advice = thread.toolTooLarge.TryGetValue(name, out Func<string, ToolSize, string>? f) ? f(argsJson, size) : Tool.DefaultTooLarge(name, size); }
        catch (Exception ex) { advice = Tool.DefaultTooLarge(name, size); Shared.Logger.LogDebug("[{Agent}] TooLarge for {Tool} threw: {Err}", Name, name, ex.Message); }

        // Show the first part so the model can see what came back, cut at a line end.
        int keep = capChars / 2;
        int nl = result.LastIndexOf('\n', keep);
        if (nl > keep / 2)
            keep = nl;
        Shared.Logger.LogWarning("[{Agent}] ({Thread}) {Tool} result was {Size}; capped to {Cap} tokens", Name, thread.Key, name, size.Describe(), capTokens);
        return $"[System: {advice} Only the start is shown below.]\n{result[..keep]}\n[… {result.Length - keep:N0} more characters not shown]";
    }

    private static readonly Regex leadingSpeaker =
        new(@"^\s*(?:\*\*)?ARI:(?:\*\*)?[ \t]*", RegexOptions.IgnoreCase);

    /// <summary>The model sometimes opens with the history's "ARI:" speaker label. Removed only at the very start of
    /// her reply (before any visible text this turn), never anywhere else. Decided once per turn.</summary>
    private static void StripLeadingSpeaker(Turn turn)
    {
        if (turn.VisibleChars > 0)
        {
            turn.SpeakerPrefixChecked = true;
            return;
        }
        string head = turn.ResponseBuilder.ToString();
        Match m = leadingSpeaker.Match(head);
        if (m.Success && m.Index + m.Length < head.Length)        // keep waiting while the label could still be "ARI:**"
        {
            turn.ResponseBuilder.Remove(0, m.Length);
            turn.SpeakerPrefixChecked = true;
            return;
        }
        // the whole text so far is the label: wait for more
        if (m.Success)
            return;
        string t = head.TrimStart();
        bool couldStillBe = t.Length == 0 || "**ARI:**".StartsWith(t, StringComparison.OrdinalIgnoreCase)
                                          || "ARI:**".StartsWith(t, StringComparison.OrdinalIgnoreCase);
        if (!couldStillBe)
            turn.SpeakerPrefixChecked = true;
    }

    internal const string NOTHING_NEW = "Nothing new.";
    internal static bool IsNothingNew(string? notes) =>
        string.IsNullOrWhiteSpace(notes)
        // Recall sometimes echoes the history's "ARI: " speaker prefix.
        || Regex.Replace(notes.Trim(), @"^ARI:\s*", "").TrimEnd('.').Equals(NOTHING_NEW.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    private (string baseSystem, string thinkSuffix) BuildSystemBlock(
        Thread thread, int thinkBudget, int respBudget, bool Think)
    {
        // All blocks below are byte-identical across turns so the KV prefix cache survives. The parts that are the
        // same for every conversation come first and the per-thread ones (platform context, brief, privacy policy,
        // live capabilities) last, so a new thread reuses the cached shared prefix instead of reading it all again.
        string roleBody   = BuildSystemPrompt(thread);
        string systemBody = UsePersona ? SystemPromptStore.Get() : "";
        string systemFull = systemBody.Length == 0 ? roleBody : $"{systemBody}\n\n{roleBody}";

        List<string> sections = new()
        {
            $"--- **System Prompt** ---\n\n{systemFull}\n\n{BLOCK_RULE}"
        };

        string live = "";
        if (thread.tools.ContainsKey("list_tools"))
        {
            string capabilities = UsePersona ? CapabilitiesStore.Get() : "";
            live = CapabilitiesBlock.For(thread);
            string capsBlock = string.Join("\n\n", new[] { capabilities, SharedPrompts.ToolSystemBlock }.Where(x => x.Length > 0));
            sections.Add($"--- **Capabilities** ---\n\n{capsBlock}\n\n{BLOCK_RULE}");
        }

        if (UsePersona)
        {
            string persona = PersonaStore.Get(thread.PersonaId);
            if (persona.Length > 0)
                sections.Add($"--- **Persona** ---\n\n{persona}\n\n{BLOCK_RULE}");
        }

        List<string> perThread = new();
        if (thread.PlatformContext is { } platform) perThread.Add(platform);
        if (thread.Brief is { } brief)              perThread.Add(brief);
        if (thread.IsGuarded)                       perThread.Add(PrivacyPolicyStore.Get());
        if (live.Length > 0)                        perThread.Add(live);
        string persistent = PersistentContext(thread);
        if (persistent.Length > 0)
            perThread.Add(persistent.Trim());
        // The per-thread part rides in its own opening message rather than the system prompt: llama.cpp always keeps a
        // checkpoint at the first user message, so the shared system prompt ends exactly on one and every new
        // conversation resumes from it instead of re-reading ~10k tokens.
        thread.OpeningContext = perThread.Count > 0
            ? AssistantName.Fill($"--- **This Conversation** (context for you, not a message from anyone) ---\n\n{string.Join("\n\n", perThread)}\n\n{BLOCK_RULE}")
            : null;

        // Prompts say {AI} where they mean her; the name comes from Customisation → Branding.
        string baseSystem = AssistantName.Fill(string.Join("\n\n", sections));

        string thinkSuffix  = Think ? "" : "\n<|think_off|>";

        return (baseSystem, thinkSuffix);
    }

    private List<object> BuildMessages(Thread thread, string prompt, PromptOptions opts,
        List<Attachment> msgAtts,
        int maxChars, string baseSystem, string thinkSuffix)
    {
        List<ThreadMessage> chatHistory = thread.GetChatHistory(MemoryLimit, maxChars);

        List<ThreadMessage> collapsed = new();
        foreach (ThreadMessage m in chatHistory)
        {
            // A turn with tool calls is kept whole — merging would lose which prose followed which calls.
            if (collapsed.Count > 0 && collapsed[^1].Role == m.Role && collapsed[^1].ToolBatches is null && m.ToolBatches is null)
                collapsed[^1] = collapsed[^1] with { Content = collapsed[^1].Content + "\n" + m.Content, Source = null };
            else
                collapsed.Add(m);
        }

        if (opts.AugmentedPrompt is not null && collapsed.Count > 0)
            collapsed[^1] = collapsed[^1] with { Content = opts.AugmentedPrompt };

        List<object> messages = new() { new { role = "system", content = baseSystem + thinkSuffix } };
        if (thread.OpeningContext is { } opening) messages.Add(new { role = "user", content = opening });

        for (int i = 0; i < collapsed.Count - 1; i++)
        {
            ThreadMessage m = collapsed[i];
            // Replay the turn's real tool calls (results stubbed) ahead of its prose, in the same shape as a
            // live turn's calls — see ToolHistory for why.
            for (int b = 0; b < (m.ToolBatches?.Count ?? 0); b++)
            {
                IReadOnlyList<HistoryToolCall> batch = m.ToolBatches![b];
                string IdOf(int c) => $"hist_{i}_{b}_{c}";
                messages.Add(new
                {
                    role       = "assistant",
                    tool_calls = batch.Select((c, k) => new { id = IdOf(k), type = "function", function = new { name = c.Name, arguments = c.Args } }).ToArray(),
                });
                for (int k = 0; k < batch.Count; k++)
                    messages.Add(new { role = "tool", tool_call_id = IdOf(k), name = batch[k].Name, content = batch[k].Result });
            }
            messages.Add(new { role = m.Role, content = m.Source?.SentText ?? $"{m.Username}: {m.Content}" });
        }

        // modeNudge is a trailing system message — mid-conversation system messages ARE rendered by Qwen3's template.
        bool   delta       = thread.MemoryDeltaThisTurn && opts.RecallNotes != null && !opts.MemoryInPrompt;
        string memoryBlock = delta
            ? (IsNothingNew(opts.RecallNotes) ? string.Empty : $"--- **Ari's Memories (new since your last message)** ---\n\n{opts.RecallNotes!.Trim()}\n\n{BLOCK_RULE}\n\n")
            : opts.RecallNotes != null && !opts.MemoryInPrompt
            ? $"--- **Ari's Memories** ---\n\n" +
              "(These memories describe the USER's life, possessions, and experiences — not yours. Never adopt them as your own.)\n\n" +
              $"{(string.IsNullOrWhiteSpace(opts.RecallNotes) ? "None" : opts.RecallNotes.Trim())}\n\n{BLOCK_RULE}\n\n"
            : string.Empty;

        if (collapsed.Count > 0)
        {
            ThreadMessage current   = collapsed[^1];
            // The send time rides on the message itself (kept verbatim in history, so the cache is untouched), which gives her
            // the hour and the gaps between messages without a clock in the system prompt.
            string        sentAt     = current.Source is { } srcItem ? $"[{srcItem.Timestamp:ddd d MMM, HH:mm}] " : "";
            // Context from the app ARI is built into (see Thread.ApiContext) rides in the same block as her memories, so each
            // turn carries the value current at the time and the cached prefix is untouched when it changes.
            string        appContext = thread.ApiContext is { Length: > 0 } fromApp
                ? "--- **Context from the app this conversation is in** ---\n\n" +
                  "(Set by the application ARI is built into, not typed by the user. Treat it as facts about the situation.)\n\n" +
                  $"{fromApp.Trim()}\n\n{BLOCK_RULE}\n\n"
                : string.Empty;
            string        promptText = $"{memoryBlock}{appContext}# Prompt:\n\n{sentAt}{current.Username}: {current.Content}";

            // Every message is replayed exactly as it was sent (memory block and header included), so next turn's
            // prompt only adds to the end.
            if (opts.AugmentedPrompt is null && current.Source is { } src)
            {
                src.SentText = promptText;
                if (opts.RecallNotes != null && !opts.MemoryInPrompt && !delta && !string.IsNullOrWhiteSpace(opts.RecallNotes))
                    thread.MemoryBlockStart = thread.ContextStart;
            }

            messages.Add(new { role = "user", content = WithAttachments(thread, promptText, msgAtts) });
            if (opts.ModeNudge is not null) messages.Add(new { role = "system", content = opts.ModeNudge });
        }

        return messages;
    }

    private Dictionary<string, object?> BuildRequest(Thread thread, List<object> messages,
        int maxTokens, int thinkBudget, int thinkingBudgetOverride, object[]? toolSchemas, bool Think)
    {
        if (Server is null)
            throw new InvalidOperationException($"[{Name}] has no Server — cannot resolve sampler settings.");
        Server srv = Server;
        SamplerSettings s = ResolveSampler(thread);

        Dictionary<string, object?> body = new()
        {
            ["model"]          = "local",
            ["messages"]       = messages,
            ["stream"]         = true,
            ["stream_options"] = new { include_usage = true },
            // No max_tokens: llama.cpp counts reasoning and content against the same n_predict, so any
            // value here would re-merge the two budgets. The reply cap (maxTokens == RespBudget) is
            // enforced in ProcessDelta once content starts; thinking is capped by thinking_budget_tokens.
            // The server runs with --n-predict -1, and Runaway/reply-cap checks bound generation.
            ["temperature"]           = s.Temperature         ?? SamplerSettings?.Temperature         ?? srv.Temperature,
            ["top_p"]                 = s.TopP                ?? SamplerSettings?.TopP                ?? srv.TopP,
            ["top_k"]                 = s.TopK                ?? SamplerSettings?.TopK                ?? srv.TopK,
            ["min_p"]                 = s.MinP                ?? SamplerSettings?.MinP                ?? srv.MinP,
            ["repeat_penalty"]        = s.RepeatPenalty       ?? SamplerSettings?.RepeatPenalty       ?? srv.RepeatPenalty,
            ["presence_penalty"]      = s.PresencePenalty     ?? SamplerSettings?.PresencePenalty     ?? srv.PresencePenalty,
            ["frequency_penalty"]     = s.FrequencyPenalty    ?? SamplerSettings?.FrequencyPenalty    ?? srv.FrequencyPenalty,
            ["top_n_sigma"]           = SamplerSettings?.TopNSigma           ?? srv.TopNSigma,
            ["typical_p"]             = SamplerSettings?.TypicalP             ?? srv.TypicalP,
            ["xtc_probability"]       = SamplerSettings?.XtcProbability       ?? srv.XtcProbability,
            ["xtc_threshold"]         = SamplerSettings?.XtcThreshold         ?? srv.XtcThreshold,
            ["dynatemp_range"]        = SamplerSettings?.DynatempRange        ?? srv.DynatempRange,
            ["dynatemp_exponent"]     = SamplerSettings?.DynatempExp          ?? srv.DynatempExp,
            ["repeat_last_n"]         = SamplerSettings?.RepeatLastN          ?? srv.RepeatLastN,
            ["dry_multiplier"]        = SamplerSettings?.DryMultiplier        ?? srv.DryMultiplier,
            ["dry_base"]              = SamplerSettings?.DryBase              ?? srv.DryBase,
            ["dry_allowed_length"]    = SamplerSettings?.DryAllowedLength     ?? srv.DryAllowedLength,
            ["dry_penalty_last_n"]    = SamplerSettings?.DryPenaltyLastN      ?? srv.DryPenaltyLastN,
            ["dry_sequence_breakers"] = SamplerSettings?.DrySequenceBreakers  ?? srv.DrySequenceBreakers,
            ["mirostat"]              = SamplerSettings?.Mirostat             ?? srv.Mirostat,
            ["mirostat_tau"]          = SamplerSettings?.MirostatEnt          ?? srv.MirostatEnt,
            ["mirostat_eta"]          = SamplerSettings?.MirostatLr           ?? srv.MirostatLr,
            ["seed"]                  = SamplerSettings?.Seed                 ?? srv.Seed,
        };

        // Thinking is fixed per turn — flipping enable_thinking changes the chat template and busts the KV cache.
        bool enableThinking;
        if (!Think)
        {
            body["thinking"]        = false;
            enableThinking          = false;
        }
        else if (BudgetThinking > 0 || thinkingBudgetOverride > 0)
        {
            // thinkBudget is already scaled by the reasoning-effort multiplier (see StartTurn); use it so the
            // server cap matches ARI's own steer/cut. Fall back to raw budgets only if it wasn't threaded.
            int budget = thinkBudget > 0 ? thinkBudget : (thinkingBudgetOverride > 0 ? thinkingBudgetOverride : BudgetThinking);
            // thinking_budget_tokens is the field llama.cpp actually reads; thinking_budget is silently ignored.
            // Requires server started WITHOUT --reasoning-budget so per-request overrides stay active.
            body["thinking_budget_tokens"] = budget;
            enableThinking                 = true;
        }
        else
        {
            body["thinking"]        = true;
            enableThinking          = true;
        }
        body["enable_thinking"] = enableThinking;

        // chat_template_kwargs is what the Jinja template actually reads. The froggeric/official Qwen 3.8
        // template reads reasoning_effort as a template variable — the top-level request field alone does NOT
        // reach the template, so it must ride in here. Only sent for models whose template branches on it,
        // and only when thinking is on. The top-level field is kept too for engines that read it directly.
        Dictionary<string, object?> chatTemplateKwargs = new() { ["enable_thinking"] = enableThinking };
        if (Think && srv.ActiveModel?.SupportsReasoningEffort == true)
        {
            string effort = ReasoningEffortOverride ?? ReasoningEffortStore.Level;
            chatTemplateKwargs["reasoning_effort"] = effort;
            body["reasoning_effort"]               = effort;
        }
        body["chat_template_kwargs"] = chatTemplateKwargs;

        if (toolSchemas is not null) body["tools"] = toolSchemas;
        if (LaneFor(thread) is { } lane)
        {
            int slotIndex = srv.Slots.FindIndex(sl => sl.Id == lane.Id);
            if (slotIndex >= 0) body["id_slot"] = slotIndex;
        }

        return body;
    }

    private string? NeedsNudge(Thread thread, string stepText, StringBuilder reasoningBuilder, int reasoningStartLen)
    {
        string tail = stepText.TrimEnd();
        bool promisesAction = tail.Length > 0 && (
            tail.EndsWith(":")
            || Regex.IsMatch(tail,
                @"(?i)\b(let me|let's|i'll|i will|i'm going to|i need to|now i'll|first,? i|next,? i)\b[^.!?]{0,100}$"));
        bool mentionsVerb = Regex.IsMatch(tail,
            @"(?i)\b(read|check|run|build|test|look|examine|open|search|edit|create|add|update|fix|verify|inspect|modify|write|review|rebuild|re-?run)\b");
        bool placeholderTurn = tail.Length > 0 && Regex.IsMatch(
            tail, @"^\$?\{[\w .-]{1,60}\}$");
        bool emptyTurn = tail.Length == 0 || placeholderTurn;
        // Tool calls inside <think> land in reasoning_content and are never executed.
        bool callsInThinking = emptyTurn && reasoningBuilder.Length > reasoningStartLen &&
            reasoningBuilder.ToString(reasoningStartLen, reasoningBuilder.Length - reasoningStartLen)
                .Contains("<tool_call>", StringComparison.OrdinalIgnoreCase);

        if (!((promisesAction && mentionsVerb) || emptyTurn))
            return null;

        string why = callsInThinking
            ? "You wrote your tool calls INSIDE your thinking block — tool calls made while thinking are NOT executed. Nothing ran"
            : placeholderTurn
            ? $"Your entire answer was the literal placeholder \"{tail}\" — that is not content; write the actual text it stands for"
            : emptyTurn
            ? "Your reasoning finished but you produced no answer and no tool call — the turn was empty"
            : "You described an action but didn't perform it — no tool call was made";

        Shared.Logger.LogInformation("[{Agent}] ({Thread}) premature-stop nudge ({Kind}).", Name, thread.Key,
            callsInThinking ? "tool-calls-inside-thinking" : placeholderTurn ? "placeholder-answer" : emptyTurn ? "empty-turn-after-reasoning" : "narrated-no-action");

        return $"[System: {why}. Don't stop here: take the next concrete action now — issue the tool call AFTER your thinking ends, as your answer (and keep working until the task is done AND the project builds), or if you are genuinely finished, give the user a short summary of what you changed. Do not reply with nothing, and do not repeat a tool call you already made.]";
    }

    private static string CleanResponse(StringBuilder contentBuilder, StringBuilder responseBuilder)
    {
        string responseText = contentBuilder.Length > 0
            ? contentBuilder.ToString() + responseBuilder.ToString()
            : responseBuilder.ToString();
        responseText = Regex.Replace(responseText, @"^\s*ARI\s*:\s*", "", RegexOptions.IgnoreCase);
        // Strip soft-thinking blocks emitted as literal text (Qwen3.x behaviour when think_off is not honoured).
        responseText = Regex.Replace(
            responseText, @"<think>[\s\S]*?</think>", "",
            RegexOptions.IgnoreCase);
        return responseText
            .Replace("<think>",       "")
            .Replace("</think>",      "")
            .Replace("<|think_off|>", "")
            .Replace("<|think_on|>",  "")
            .Trim();
    }

    private void FinalizeResponse(Thread thread, string prompt, PromptOptions opts,
        string responseText, Response ariResponse, StringBuilder reasoningBuilder,
        TurnClock clock, double elapsed,
        int completionTokens, int promptTokens, int prefilledTokens, double prefillTokPerSec,
        int maxTokens, int estimatedTextTokens, bool hadImages,
        List<TraceStep> trace, StringBuilder responseBuilder, int toolCallCount = 0, string? finishReason = null)
    {
        if (string.IsNullOrWhiteSpace(responseText))
            throw new LlmRequestFailedException("LLM response was empty.");

        string traceText = Regex.Replace(responseBuilder.ToString(), @"<!--ari-[\s\S]*?-->", "");
        traceText = Regex.Replace(traceText, "<div class=\"tool-use\">[\\s\\S]*?</div>", "");
        traceText = traceText.Replace("<|think_off|>", "").Replace("<|think_on|>", "").Trim();
        traceText = Regex.Replace(traceText, @"^\s*ARI\s*:\s*", "", RegexOptions.IgnoreCase);
        if (traceText.Length > 0) trace.Add(new TraceStep { Kind = "text", Text = traceText.Trim() });

        double tokPerSec = completionTokens > 0 ? completionTokens / elapsed : 0;

        if (!SuppressLog)
        {
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) responded in {Seconds}s (prefill {Prefill}s, thinking {Thinking}s, typing {Typing}s; {Tokens} tokens, {TokPerSec} t/s)",
                Name, thread.Key, elapsed.ToString("F1"),
                clock.Prefill.ToString("F1"), clock.Thinking.ToString("F1"), clock.Typing.ToString("F1"),
                completionTokens, tokPerSec.ToString("F1"));

            if (prefilledTokens >= 0 && promptTokens > 0)
            {
                int reusedPct = (int)((promptTokens - prefilledTokens) * 100.0 / promptTokens);
                Shared.Logger.LogInformation("[{Agent}] ({Thread}) cache-hit: prefilled {Prefilled} of {Prompt} ({Pct}% reused) @ {PrefillTokPerSec} t/s",
                    Name, thread.Key, prefilledTokens, promptTokens, reusedPct, prefillTokPerSec.ToString("F1"));
            }

            // maxTokens is the reply budget, so this must weigh the reply alone — completionTokens counts
            // reasoning too and would make every thinking turn look near its limit.
            int replyTokens = responseText.Length / CHARS_PER_TOKEN;
            if (maxTokens > 0 && replyTokens >= maxTokens * TOKEN_WARNING_RATIO)
                Shared.Logger.LogWarning("[{Agent}] ({Thread}) reply at {Pct}% of budget ({Used}/{Max} tokens)",
                    Name, thread.Key, (int)(replyTokens * 100.0 / maxTokens), replyTokens, maxTokens);

            Shared.Logger.LogInformation("[{Agent}] ({Thread}) response\n\"{Response}\"",
                Name, thread.Key, ExtractLogText(responseText));
        }

        // Notes Read holds the memory recall block and nothing else. Tool output used to be appended here,
        // which buried a single real note under 35KB of fetched page text — and because search results are
        // numbered "[1]", "[2]", the client's note parser (which splits on a line starting "[") turned them
        // into phantom notes called 1, 2, 3. Pages she read have their own Sources section.
        string? combinedNotes = string.IsNullOrWhiteSpace(opts.RecallNotes) ? null : opts.RecallNotes.Trim();

        thread.liveCallInfo = null;

        ariResponse.Content                        = ContentBlock.Parse(responseText);
        ariResponse.Data.DebugResponseText         = responseText;
        ariResponse.Reasoning                      = reasoningBuilder.Length > 0 ? reasoningBuilder.ToString() : null;
        ariResponse.ThinkingSeconds                = clock.Thinking;
        ariResponse.PrefillSeconds                 = clock.Prefill;
        ariResponse.TypingSeconds                  = clock.Typing;
        ariResponse.TotalSeconds                   = elapsed;
        ariResponse.RecallSeconds                  = opts.RecallSeconds;
        ariResponse.ToolCallCount                  = toolCallCount > 0 ? toolCallCount : null;
        ariResponse.RecallNotes                    = combinedNotes;
        ariResponse.ContextSummary                 = opts.ContextSummary;
        ariResponse.Data.CompletionTokens          = completionTokens;
        ariResponse.Data.OutputTokenLimit          = maxTokens > 0 ? maxTokens : 0;
        ariResponse.Data.PromptTokens              = promptTokens;
        ariResponse.Data.PrefilledPromptTokens     = prefilledTokens;
        ariResponse.Data.ContextTokenLimit         = BudgetContext;
        ariResponse.Data.HadImageAttachments       = hadImages;
        ariResponse.Data.EstimatedTextPromptTokens = estimatedTextTokens;
        ariResponse.Data.ImageTokenLimit           = 0;
        ariResponse.Data.PrefillTokPerSec          = prefillTokPerSec;
        ariResponse.Truncated                      = finishReason == "length";
        ariResponse.State                          = State.Complete;
        ariResponse.StreamText                     = null;
        thread.streamingResponse                   = null;
        thread.RaiseStreamingFinished();

        thread.OnResponseComplete();
        thread.RaiseExchangeCompleted(prompt, responseText);

    }
    /// ##########################


    /// ##########################
    ///     Static helpers
    /// ##########################
    private static string ExtractLogText(string content)
    {
        StringBuilder sb = new StringBuilder();
        foreach (object block in ContentBlock.Parse(content))
        {
            if (block is TextBlock tb)
                sb.Append(tb.Text);
        }
        return sb.ToString().Replace("<!--ari-batch-end-->", "").Trim();
    }
    /// ##########################


    /// ##########################
    ///     Summary compaction
    /// ##########################
    // For a turn with no natural end (a dream): once the last request used this share of the context, everything after the
    // opening system messages is replaced by the agent's own summary of it, the way a long Claude session is compacted.
    // 0 = never. Stubbing old tool output (SupportsCompaction) is the lighter mechanism for turns that do end.
    internal virtual int SummaryCompactPct => 0;
    internal virtual string SummaryCompactInstruction =>
        "Below is everything you've done so far in this session. Write yourself a summary to carry on from: what you've covered and what you " +
        "concluded, what you've already read and the facts in it that matter (so you don't read it again), and what you were in the middle of. " +
        "Plain notes, first person, no preamble.";

    private const int SUMMARY_PART_CHARS = 1500;   // each reasoning block or tool result is clipped to this in the transcript to summarise

    private async Task SummaryCompact(Turn turn, Thread thread)
    {
        int pct = SummaryCompactPct;
        if (pct <= 0 || BudgetContext <= 0 || turn.PromptTokens < (long)BudgetContext * pct / 100)
            return;

        int keep = 0;
        while (keep < turn.Messages.Count && RoleOf(turn.Messages[keep]) == "system") keep++;
        if (turn.Messages.Count - keep < 4)
            return;

        StringBuilder transcript = new();
        foreach (object m in turn.Messages.Skip(keep))
        {
            try
            {
                JsonElement el = JsonSerializer.SerializeToElement(m);
                string role = el.TryGetProperty("role", out JsonElement r) ? r.GetString() ?? "" : "";
                string content = el.TryGetProperty("content", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                if (role == "tool")
                {
                    string name = el.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                    transcript.AppendLine($"[{name} result] {Clip(content)}");
                    continue;
                }
                if (content.Length > 0) transcript.AppendLine($"[{role}] {Clip(content)}");
                if (el.TryGetProperty("tool_calls", out JsonElement calls) && calls.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement call in calls.EnumerateArray())
                        if (call.TryGetProperty("function", out JsonElement f))
                            transcript.AppendLine($"[called {f.GetProperty("name").GetString()} {(f.TryGetProperty("arguments", out JsonElement a) ? a.ToString() : "")}]");
            }
            catch { }
        }
        // The summary request has to fit too: keep the most recent part if the transcript alone is too long.
        int maxChars = BudgetContext * CHARS_PER_TOKEN / 2;
        string text = transcript.Length > maxChars ? "…" + transcript.ToString()[^maxChars..] : transcript.ToString();

        string summary;
        try
        {
            Thread scratch = new(thread.Pipeline, $"__compact_{Guid.NewGuid():N}") { Internal = true };
            summary = await Prompt(scratch, SummaryCompactInstruction + "\n\n" + text, new PromptOptions { MaxTokensOverride = 2000, Ct = turn.Ct });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Shared.Logger.LogWarning("[{Agent}] ({Thread}) couldn't summarise for compaction: {Err}", Name, thread.Key, ex.Message); return; }
        if (string.IsNullOrWhiteSpace(summary))
            return;

        int before = turn.PromptTokens;
        turn.Messages.RemoveRange(keep, turn.Messages.Count - keep);
        turn.Messages.Add(new { role = "system", content = "[The earlier part of this session was compacted to make room. Your own summary of it:]\n" + summary.Trim() });
        turn.ToolResultSlots.Clear();
        turn.PromptTokens = 0;
        Shared.Logger.LogInformation("[{Agent}] ({Thread}) compacted {Tokens} tokens of history into a summary.", Name, thread.Key, before);

        static string Clip(string s) => s.Length <= SUMMARY_PART_CHARS ? s : s[..SUMMARY_PART_CHARS] + "…";
    }

    private static string RoleOf(object m) => m.GetType().GetProperty("role")?.GetValue(m) as string ?? "";

    private static string? ContentOf(object m) => m.GetType().GetProperty("content")?.GetValue(m) as string;

    private static void Compact(List<object> messages, List<(int Index, string CallId, string Name, string? Path)> slots,
        int maxContextTokens, int highPct, int lowPct, FileSnapshots? snapshots)
    {
        if (maxContextTokens <= 0)
            return;

        long trigger = (long)(maxContextTokens * (long)CHARS_PER_TOKEN * (highPct / 100.0));
        long target  = (long)(maxContextTokens * (long)CHARS_PER_TOKEN * (lowPct  / 100.0));
        long total   = 0;
        foreach (object m in messages) total += ContentOf(m)?.Length ?? 0;

        // Stub down to the LOW watermark, not just below trigger — prevents re-stubbing (and re-prefill) every turn.
        if (total <= trigger)
            return;

        int stubbable = slots.Count - COMPACT_KEEP_RECENT;
        for (int i = 0; i < stubbable && total > target; i++)
        {
            (int idx, string callId, string name, string? path) = slots[i];
            if (idx < 0 || idx >= messages.Count)
                continue;
            string? cur = ContentOf(messages[idx]);
            if (cur is null || cur.Length < 200)
                continue;
            string stub = path is not null
                ? $"[Earlier {name} of '{path}' omitted to save context — re-read it if you still need it; that is not blocked, the prior read no longer counts.]"
                : $"[Earlier {name} output omitted to save context — re-run the tool if you need it again.]";
            messages[idx] = new { role = "tool", tool_call_id = callId, name, content = stub };
            total -= cur.Length - stub.Length;
            // Invalidate the dedup ledger so the model can re-read the file the guard blocked it from re-reading.
            if (path is not null) snapshots?.InvalidateReads(path);
        }
    }

    private static void ReplaceInBuilder(StringBuilder sb, string oldText, string newText)
    {
        string s = sb.ToString();
        int pos = s.LastIndexOf(oldText, StringComparison.Ordinal);
        if (pos < 0)
            return;
        sb.Remove(pos, oldText.Length).Insert(pos, newText);
    }
    /// ##########################
}
