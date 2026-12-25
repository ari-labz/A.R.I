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
    
    // Registered eagerly to skip the request_tools round trip; empty defers all.
    public string[]? PreloadedTools { get; init; }
    public bool ReadOnly { get; init; }
    // Higher runs first and ties are FIFO.
    public int Priority { get; init; }

    internal virtual string[] StopAt => [];

    // Background work that stops while anyone is on a call.
    internal virtual bool WaitsForCalls => false;
    public bool Enabled { get; init; }
    public int BudgetResponse { get; init; } = -1;
    public int MaxToolCalls { get; set; }
    public bool Think { get; set; }
    public string? ReasoningEffortOverride { get; init; }
    // 0 is no limit.
    public int BudgetThinking { get; init; }
    // Empty means each turn takes a free slot on the server.
    public string? SlotName { get; set; }
    public SamplerSettings? SamplerSettings { get; set; }
    // A slot may be configured bigger than its server, so never budget past the server.
    [JsonIgnore] internal int BudgetContext => ClampToServer(Slot?.ContextLimit ?? (Floating ? Server?.FreeLanes().Select(l => l.ContextLimit).DefaultIfEmpty(0).Max() ?? 0 : 0));
    private int ClampToServer(int budget) => Server?.ContextSize is > 0 and var size && budget > size ? size : budget;

    [JsonIgnore] internal bool Floating { get; set; }

    // Stubs the oldest tool outputs one at a time once usage passes CompactHighPct.
    public bool SupportsCompaction { get; init; }
    public int CompactHighPct { get; init; } = 80;
    public int CompactLowPct { get; init; } = 60;
    public bool NativeTools { get; init; } = true;

    // Off on autonomic agents.
    public bool UsePersona { get; init; }
    /// ##########################


    /// ##########################
    ///     Runtime-only
    /// ##########################
    [JsonIgnore] public string Endpoint { get; internal set; } = "";
    [JsonIgnore] internal Server?    Server { get; set; }
    [JsonIgnore] internal NamedSlot? Slot   { get; set; }
    [JsonIgnore] internal LLMQueue? Queue { get; set; }

    // With a unified cache one conversation can use the whole server; otherwise its slot is the limit.
    private int RealContext(Thread thread) =>
        Server is null ? BudgetContext
        : Server.UnifiedCache ? Server.ContextSize
        : LaneFor(thread)?.ContextLimit ?? Server.ContextSize;

    private NamedSlot? LaneFor(Thread thread) =>
        Floating && Server is not null ? Server.AssignedLane(thread.PoolLanes)
        : Slot is null || Server is null ? Slot : Server.LaneFor(Slot, thread.PoolLanes);

    [JsonIgnore] internal Action<string, ThreadPhase>? OnPhaseChange { get; set; }

    // 0 is unlimited.
    [JsonIgnore] internal virtual int  MemoryLimit => 0;
    internal virtual bool SuppressLog => false;
    [JsonIgnore] internal virtual bool LogReasoning    => false;
    /// ##########################


    /// ##########################
    ///     Constants
    /// ##########################
    // The measured rate for real code.
    private const int    CHARS_PER_TOKEN     = 4;
    private const double TOKEN_WARNING_RATIO = 0.8;
    // The N most recent tool outputs are never stubbed.
    private const int    COMPACT_KEEP_RECENT = 3;
    private const int MAX_DEGRADE_EVENTS = 5;
    // How many times a spent reply budget is continued before the turn ends.
    private const int    MAX_BUDGET_CONTINUES = 3;
    // Past this share of the context she is asked to stop and report, before the model server cuts her off.
    private const int    WRAP_UP_PCT          = 85;
    private static readonly int[] ROOM_MARKS  = [50, 70];
    // Tool steps in a row with nothing said to the user before she's asked for a one-line update.
    private const int    SILENT_STEPS_UPDATE  = 6;
    // A rough size for one picture in the prompt; text is counted from its characters.
    private const int    IMAGE_TOKENS_ESTIMATE = 1500;
    // Past this share of the budget it stops even mid-sentence.
    private const double BUDGET_GRACE        = 1.25;
    private const int AVERAGE_RESPONSE_WINDOW = 25;
    private const string ATTACHMENT_DIVIDER  = "-------------------";
    private const int MAX_IMAGES_SHOWN = 4;
    private static readonly TimeSpan sendLockTimeout = TimeSpan.FromSeconds(90);
    private const double CONTEXT_CHAR_MULTIPLIER = 3.5;

    // A tool call starts a fresh step, so the thinking budget is per step.
    private const int RUNAWAY_THINK_TOKENS = 16000;
    private const string RUNAWAY_STEER_MESSAGE =
        "[System: You have been thinking for a very long time in this one step. Stop thinking now. Act on what you have: call the tool you need, or answer.]";

    // Sent at the end of the sentence in progress.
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
    // Fresh per turn, since one agent can serve many threads at once.
    internal class ToolTurnState { }
    internal virtual ToolTurnState NewTurnState() => new();
    internal virtual void OnBatchStart(ToolTurnState state) { }
    internal virtual string? OnToolStreaming(Thread thread, ToolTurnState state, string name, string partialArgs) => null;
    internal Func<Thread, ToolTurnState, string, string, string?>? OnToolStreamingPipeline { get; set; }
    internal virtual void OnToolAdded(ToolTurnState state, List<object> messages, string toolName, string callId, string argsJson, string result, int addedIndex) { }
    internal virtual bool ShouldBreak(Thread thread, ToolTurnState state, bool productiveBatch) => false;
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

    internal virtual string OnPrompt(Thread thread, string prompt, PromptOptions opts) => prompt;
    internal Func<Thread, string, PromptOptions, string>? OnPromptPipeline { get; set; }

    internal virtual string? OnStreamingDelta(Thread thread, string delta) => null;
    internal Func<Thread, string, string?>? OnStreamingDeltaPipeline { get; set; }

    internal virtual string? OnThinkingDelta(Thread thread, string delta) => null;
    internal Func<Thread, string, string?>? OnThinkingDeltaPipeline { get; set; }

    private bool MayUseBrowser(Thread thread) => thread.IsAdminChat && !ReadOnly && !thread.ReadOnlyTools && ToolRegistry.IsEnabled("browser");

    private bool MayUse(Thread thread, string toolName) =>
        !(ReadOnly || thread.ReadOnlyTools) || (thread.toolAccess.TryGetValue(toolName, out ToolAccess access) && access == ToolAccess.Read);

    // Tokens of thought one step may take before it is told to act.
    internal virtual int StepThinkLimit(Thread thread) => RUNAWAY_THINK_TOKENS;

    internal virtual string? OnToolCall(Thread thread, ToolTurnState state, string name, string callId, string argsJson) => null;
    internal Func<Thread, string, string, string?>? OnToolCallPipeline { get; set; }

    internal virtual string OnToolResult(Thread thread, ToolTurnState state, string name, string argsJson, string result) => result;
    internal Func<Thread, string, string, string>? OnToolResultPipeline { get; set; }

    internal virtual bool UseSystemContinuation => false;
    internal virtual string? OnStepComplete(Thread thread, string stepText, bool hadTools) => null;
    internal Func<Thread, string, bool, string?>? OnStepCompletePipeline { get; set; }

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
        // Bounded so a stuck turn fails loudly instead of hanging every future message.
        bool acquired = await thread.sendLock.WaitAsync(sendLockTimeout, opts.Ct);
        if (!acquired)
            throw new TimeoutException("ARI is still finishing a previous message on this thread — please wait a moment and try again.");
        // Blocking tools watch thread.Ct, so it must be this turn's token for stop to reach them.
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
                thread.streamingResponse.Content   = ContentBlock.Parse(thread.CutReplyTo ?? thread.streamedText);
                if (thread.CutReplyTo is not null)
                    thread.streamingResponse.StreamText = null;
                thread.streamingResponse.Reasoning = string.IsNullOrEmpty(thread.streamedReasoning) ? null : thread.streamedReasoning;
                thread.streamingResponse.State     = thread.CutReplyTo is null ? State.Cancelled : State.Complete;
            }
            thread.CutReplyTo        = null;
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

    private sealed class TurnClock
    {
        public double Prefill, Thinking, Typing;
        private DateTime sent;
        private DateTime? lastDelta;

        public void RequestSent()
        {
            sent = DateTime.UtcNow;
            lastDelta = null;
        }

        // Timing only; the user-facing phase comes from semantic events.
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
                    if (reasoning)
                        Thinking += gap;
                    else if (isContent)
                        Typing += gap;
                }
            }
            lastDelta = now;
        }
    }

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

        // Reviews already started finish and make their edits first.
        try { await turn.ReflectChain; } catch { }
        await ApplyPendingEdits(turn, thread, waitForAnimation: true);

        const string ARI_PREFIX = "ARI: ";
        string toolFacts = ToolFacts(turn, out bool changedFiles);
        // A report on work is checked against what the tools showed.
        bool work = thread.Pipeline == ThreadPipeline.Code || changedFiles;
        string whole = turn.ResponseBuilder.ToString();
        string reply = work ? whole : whole[Math.Clamp(turn.ReflectedChars, 0, whole.Length)..];
        if (reply.StartsWith(ARI_PREFIX, StringComparison.OrdinalIgnoreCase))
            reply = reply[ARI_PREFIX.Length..];
        reply = reply.TrimEnd();
        List<string> hits = settings.BannedPhrases.Where(b => reply.Contains(b, StringComparison.OrdinalIgnoreCase)).ToList();
        // Changing files and saying it works is the claim that most needs checking.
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
        foreach (ReplyEdit edit in edits)
            turn.PendingEdits.Enqueue(edit);
        await ApplyPendingEdits(turn, thread, waitForAnimation: true);
    }

    private static readonly HashSet<string> changeTools = new(StringComparer.OrdinalIgnoreCase) { "edit_file", "edit_files", "write_file", "edit_xlsx", "edit_docx", "write_xlsx", "write_docx", "write_pptx", "write_pdf", "delete_file", "move_file" };
    private static readonly HashSet<string> runTools    = new(StringComparer.OrdinalIgnoreCase) { "shell", "shell_session", "run_command", "build_project", "run_code" };

    // Facts needing no judgement, worked out from the order the tools ran in.
    private static string ToolFacts(Turn turn, out bool changedFiles)
    {
        int lastChange = -1, lastRun = -1, changes = 0, tools = 0, i = 0;
        foreach (object m in turn.Messages)
        {
            i++;
            try
            {
                JsonElement el = JsonSerializer.SerializeToElement(m);
                if (!el.TryGetProperty("role", out JsonElement role) || MessageRoles.Parse(role.GetString()) != MessageRole.Tool)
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
        foreach (string line in RunAndChangeFacts(turn))
            facts.AppendLine(line);
        // Without this the reflector can repeat an earlier guess about "a cap" as if it were true.
        int limited = turn.Trace.ToList().Count(t => t.Kind == TraceKind.ToolResult && (t.Text ?? "").StartsWith("[System: ", StringComparison.Ordinal)
                                                     && ((t.Text ?? "").Contains(" in a row") || (t.Text ?? "").Contains("exact ")));
        facts.AppendLine(limited == 0
            ? "FACT: no limit or guard stopped any tool call this turn. Do not add or keep claims that a cap or limit cut the work short."
            : $"FACT: a repeat guard refused {limited} tool call(s) this turn.");
        return facts.ToString().TrimEnd();
    }

    private static readonly Regex exitCodeRx =
        new(@"exit(?:\s*code)?\s*[:=]?\s*(-?\d+)", RegexOptions.IgnoreCase);

    private static List<string> RunAndChangeFacts(Turn turn)
    {
        List<string> lines = [];
        HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
        string? pendingName = null, pendingArgs = null;
        foreach (TraceStep step in turn.Trace.ToList())
        {
            if (step.Kind == TraceKind.ToolCall)
            {
                pendingName = step.Name;
                pendingArgs = step.Args;
                continue;
            }
            if (step.Kind != TraceKind.ToolResult || step.Name != pendingName)
                continue;
            string name = step.Name ?? "", result = step.Text ?? "";
            string Arg(string key)
            {
                try
                {
                    using JsonDocument d = JsonDocument.Parse(pendingArgs ?? "{}");
                    return d.RootElement.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                }
                catch { return ""; }
            }
            bool failed = result.StartsWith("Error", StringComparison.OrdinalIgnoreCase) || result.StartsWith("[Error", StringComparison.OrdinalIgnoreCase)
                       || result.StartsWith("[Blocked", StringComparison.OrdinalIgnoreCase) || result.StartsWith("[System", StringComparison.OrdinalIgnoreCase);
            if (changeTools.Contains(name) && !failed && Arg("path") is { Length: > 0 } path)
                files.Add(path);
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
        if (files.Count > 0)
            lines.Insert(0, "FACT: files changed this turn: " + string.Join(", ", files.Take(20)) + (files.Count > 20 ? $" (+{files.Count - 20} more)" : "") + ". No other file was changed.");
        if (lines.Count > 25)
            lines = [.. lines.Take(5), $"FACT: ({lines.Count - 10} more commands not listed)", .. lines.TakeLast(5)];
        return lines;
    }

    // Called only from the stream loop and the end of the turn, so nothing else is writing.
    private static readonly Regex modelMarker = new(@"<!--ari-[^>]*-->", RegexOptions.Compiled);
    private const int MAX_REFLECT_DELETE = 200;
    // A reply that is only a call is a tool call written as text.
    // About a sentence: the most one edit may delete outright.
    private static readonly Regex bareCall = new(@"^[a-z_][a-z0-9_]*\([^\n]*\)$", RegexOptions.Compiled);

    private async Task ApplyPendingEdits(Turn turn, Thread thread, bool waitForAnimation)
    {
        const string ARI_PREFIX = "ARI: ";
        while (turn.PendingEdits.TryDequeue(out ReplyEdit? edit))
        {
            string current = turn.ResponseBuilder.ToString();
            int at = current.IndexOf(edit.Old, StringComparison.Ordinal);
            // Gone or ambiguous by now.
            if (at < 0 || current.IndexOf(edit.Old, at + 1, StringComparison.Ordinal) >= 0)
                continue;
            // The reflector corrects a claim; it never takes a reply away.
            int after = current.Length - edit.Old.Length + edit.New.Length;
            turn.PeakReplyLength = Math.Max(turn.PeakReplyLength, current.Length);
            if ((edit.New.Trim().Length == 0 && edit.Old.Length > MAX_REFLECT_DELETE) || after < turn.PeakReplyLength * .6 || after < 20)
            {
                Shared.Logger.LogInformation("[{Agent}] ({Thread}) reflector edit refused (would remove too much of the reply): \"{Old}\"", Name, thread.Key, edit.Old.Length > 120 ? edit.Old[..120] + "…" : edit.Old);
                continue;
            }
            if (turn.Control is not null)
                await turn.Control($"[REWRITE]{edit.Old}\u0001{edit.New}\u0001{ReflectSettings.Load().EditStyle}");
            if (waitForAnimation)
                await Task.Delay(Math.Min(4000, 700 + edit.Old.Length * 12 + edit.New.Length * 25), turn.Ct);
            turn.ResponseBuilder.Remove(at, edit.Old.Length).Insert(at, edit.New);
            if (at < turn.ReflectedChars)
                turn.ReflectedChars += edit.New.Length - edit.Old.Length;
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) reply edited by the reflector: \"{Old}\" -> \"{New}\"", Name, thread.Key, edit.Old, edit.New);
            if (turn.Control is not null)
            {
                string visible = turn.ResponseBuilder.ToString();
                if (visible.StartsWith(ARI_PREFIX, StringComparison.OrdinalIgnoreCase))
                    visible = visible[ARI_PREFIX.Length..];
                if (turn.OnDelta is not null)
                    await turn.OnDelta(turn.ContentBuilder.ToString() + visible);
            }
        }
    }

    private void StartLiveReflect(Turn turn, Thread thread)
    {
        Reflector? reflector = Reflector.Current;
        if (reflector is null || !UsePersona || thread.Internal || thread.Pipeline != ThreadPipeline.Dialogue || ReferenceEquals(this, reflector))
            return;
        // Two reviewers editing one reply would fight.
        if (ReviewLoop.Active.Value is { } loop && ReferenceEquals(loop.Chat, thread))
            return;
        ReflectSettings.Values settings = ReflectSettings.Load();
        if (!settings.Enabled)
            return;

        string text = turn.ResponseBuilder.ToString();
        // The reply moved on with a tool call, so this is a new stretch.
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
                if (el.TryGetProperty("role", out JsonElement r) && MessageRoles.Parse(r.GetString()) == MessageRole.User && el.TryGetProperty("content", out JsonElement c) && c.ValueKind == JsonValueKind.String)
                    return c.GetString() ?? "";
            }
            catch { }
        }
        return "";
    }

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

    // Too little and true claims look unsupported.
    private const int EVIDENCE_CHARS = 2400;

    private static string ToolEvidence(Turn turn)
    {
        StringBuilder sb = new();
        foreach (object m in turn.Messages.TakeLast(40))
        {
            try
            {
                JsonElement el = JsonSerializer.SerializeToElement(m);
                if (!el.TryGetProperty("role", out JsonElement role) || MessageRoles.Parse(role.GetString()) != MessageRole.Tool)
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
        // Ct plus the queue's preempt switch, renewed each step.
        internal CancellationToken StepCt;
        /// ##########################


        /// ##########################
        ///     Budgets
        /// ##########################
        internal int ThinkBudget;
        internal int RespBudget;
        // The reply's own ceiling, never a think plus reply sum.
        internal int MaxTokens;
        // Reply tokens only; reasoning excluded.
        internal int ContentTokens;
        // Stops the step and keeps what was written.
        internal bool ReplyBudgetHit;
        // Tool markers, diffs and reasoning never count.
        internal int  VisibleChars;
        // Stops at the next sentence end instead of mid-thought.
        internal bool BudgetReached;
        internal int  BudgetContinues;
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

        internal readonly List<ToolResult> PendingImages = new();
        // Rebuilt each step by PrepareStep().
        internal object[]? ToolSchemas;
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
        internal bool     RunawaySteered;
        internal bool     SpeakerPrefixChecked;
        internal int ReasoningStartLen;
        internal bool LastStepToolOnly;
        internal TraceStep? LiveReasoning;
        internal TraceStep? LiveText;
        /// ##########################


        /// ##########################
        ///     Counters
        /// ##########################
        internal int ToolCallCount;
        internal readonly Dictionary<string, int> CallCounts = new(StringComparer.Ordinal);
        // Searching and reading are budgeted apart.
        // Only searches that returned something usable.
        internal int  ProductiveSearches;
        internal int  PagesRead;
        internal bool SearchSoftGateFired;
        internal bool SearchBlocked;
        internal bool ReadBlocked;
        internal int ParseFailures;
        internal int ConsecutiveFallbacks;
        internal int TextToolLeakRetries;
        internal int ContinueNudges;
        internal int DegradeEvents;

        // Buffered until a sentence boundary.
        internal string? PendingThinkRedirect;
        /// ##########################


        /// ##########################
        ///     Thinking budget (enforced here, not by llama-server)
        /// ##########################
        // The budget is per generation, not per turn.
        internal int StepReasoningChars;
        // The wrap-up steer waits on a sentence boundary.
        internal bool BudgetSteerQueued;
        // At 1.5x the budget the steer is forced without waiting.
        internal bool BudgetHardCut;
        /// ##########################


        /// ##########################
        ///     Output builders
        /// ##########################
        internal readonly StringBuilder ResponseBuilder = new();
        internal int  ReflectedChars;
        // Reviews run one after another.
        internal Task ReflectChain = Task.CompletedTask;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<ReplyEdit> PendingEdits = new();
        internal int PeakReplyLength;
        // Edits are measured against the longest reply, so many small cuts can't empty it.
        internal bool EmptyRetried;
        internal bool WrapUpSent;
        internal int  RoomMarkSaid;
        internal int  SilentSteps;
        internal int  VisibleAtLastStep;
        // The app's own channel, for [REWRITE] lines.
        internal Func<string, Task>? Control;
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
        // Not readonly: a mid-turn interjection splits the turn into consecutive responses.
        internal Response AriResponse;
        internal readonly List<TraceStep> Trace;
        /// ##########################


        /// ##########################
        ///     Session recording
        /// ##########################
        // So each step reports its own token and clock cost rather than a running total.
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
        internal bool ReadingWebResults;
        /// ##########################


        /// ##########################
        ///     Loop control
        /// ##########################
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
                try
                {
                    CurrentDoc = JsonDocument.Parse(payload);
                    return true;
                }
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
        List<TraceStep> trace      = new() { new TraceStep { Kind = TraceKind.Prompt, Text = prompt } };
        ariResponse.Trace = trace;
        thread.History.Add(ariResponse);
        thread.RaiseUpdated();
        thread.streamingResponse = ariResponse;
        thread.streamedText      = "";
        thread.streamedReasoning = "";

        Func<string, Task>? userDelta = opts.OnDelta;
        Func<string, Task>? onDelta   = async text => {
            if (thread.PendingSplitNotice is { } notice)
            {
                thread.PendingSplitNotice = null;
                if (userDelta is not null)
                    await userDelta("[SPLIT]" + notice);
            }
            // SplitResponse repoints this mid-turn.
            if (thread.streamingResponse is { } sr)
                sr.StreamText = text;
            if (!opts.ChatHidden)
            {
                thread.streamedText = text;
                thread.RaiseStreaming(text);
            }
            if (userDelta is not null)
                await userDelta(text);
        };

        thread.SearchesSpent = false;
        Turn turn = new(thread, opts, ariResponse, trace, NewTurnState(), onDelta);
        turn.Control = userDelta;
        /// ##########################


        /// ##########################
        ///     Token budgets
        /// ##########################
        // low x1, medium x2.5, high x5.
        int baseThinkBudget = opts.ThinkingBudget > 0 ? opts.ThinkingBudget : BudgetThinking;
        // Only touches models that support reasoning_effort.
        // The multiplier follows the effort this agent actually runs at: Engram asks for medium, but its budget was sized
        // from the global xhigh level (x5 instead of x2.5), doubling its thinking time.
        string effortLevel = ReasoningEffortOverride ?? ReasoningEffortStore.LevelFor(ServerName);
        int effortStep = Array.IndexOf(ReasoningEffortStore.Levels, effortLevel);
        double effortMult = Server?.ActiveModel?.SupportsReasoningEffort == true
            ? (effortStep >= 0 ? ReasoningEffortStore.Multipliers[effortStep] : ReasoningEffortStore.MultiplierFor(ServerName))
            : 1.0;
        turn.ThinkBudget = Think && baseThinkBudget > 0 ? (int)Math.Round(baseThinkBudget * effortMult) : 0;
        turn.RespBudget  = opts.MaxTokensOverride != 0 ? opts.MaxTokensOverride : BudgetResponse;
        // Thinking is capped server-side, so the two budgets are never summed into one wire limit.
        turn.MaxTokens   = turn.RespBudget;
        /// ##########################


        /// ##########################
        ///     Session record
        /// ##########################
        // Opened here so it covers every agent unconditionally.
        turn.Rec = SessionRecorder.BeginRun(Name, thread, prompt, turn.MaxTokens, turn.ThinkBudget,
            Think && Server?.ActiveModel?.SupportsReasoningEffort == true ? (ReasoningEffortOverride ?? ReasoningEffortStore.LevelFor(ServerName)) : null);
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
            while (turn.IsStreaming)
            {
                // Summarising runs a request of its own, which needs the slot free.
                await SummaryCompact(turn, thread);

                CancellationToken callBegan = WaitsForCalls ? await CallQuiet.Wait(turn.Ct) : CancellationToken.None;

                // Per step, so a long background turn doesn't hold the slot from live replies.
                NamedSlot? lane = Floating && Server is not null ? Server.PickLane(thread.PoolLanes, turn.EstimatedTextTokens + turn.MaxTokens) : LaneFor(thread);
                bool pooled = lane is not null && Server is not null && (Floating || Server.IsPooled(lane));
                if (pooled)
                    Server!.LaneBusy(lane!, 1);
                LLMQueue? stepQueue = pooled ? Server!.QueueForLane(lane!) : Queue;
                LLMQueue.Slot? slot;
                try { slot = stepQueue is not null ? await stepQueue.AcquireAsync((InferencePriority)Priority, turn.Ct) : null; }
                catch
                {
                    if (pooled)
                        Server!.LaneBusy(lane!, -1);
                    throw;
                }
                // A message sent while the model is still reading the conversation (before its first word) restarts the step
                // with the message in it. Reading can take minutes with a long chat and a picture; the server keeps what it
                // already read cached, so the restart is cheap. Once output has started, the mid-think checks take over.
                using CancellationTokenSource interjected = new();
                using CancellationTokenSource stepCts = slot is null
                    ? CancellationTokenSource.CreateLinkedTokenSource(turn.Ct, callBegan, interjected.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(turn.Ct, slot.Preempted, callBegan, interjected.Token);
                turn.StepCt = stepCts.Token;
                int reasoningMark = turn.ReasoningBuilder.Length, contentMark = turn.ContentBuilder.Length;
                void RestartIfStillReading()
                {
                    if (!turn.Opts.WarmOnly && turn.ReasoningBuilder.Length == reasoningMark && turn.ContentBuilder.Length == contentMark)
                        try { interjected.Cancel(); } catch (ObjectDisposedException) { }
                }
                if (!thread.Internal)
                    thread.InterjectionQueued += RestartIfStillReading;

                // A thrown or cancelled step must still release the slot.
                try
                {
        /// ##########################


                    /// ##########################
                    ///     Prepare step
                    /// ##########################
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
                        if (step is null)
                            continue;
                        using (step)
                            while (await step.IsStreaming(turn.StepCt))
                            {
                                await ProcessDelta(turn, step);
                                if (turn.ContentRunaway)
                                    break;
                                if (turn.ReplyBudgetHit)
                                    break;
                                if (turn.SteeringRedirect)
                                    break;
                                if (turn.ThinkingRedirect)
                                    break;
                                if (turn.EarlyAbort is not null)
                                    break;
                                if (turn.RunawayCall  is not null)
                                    break;
                                if (turn.TextToolLeak)
                                    break;
                            }
                    }
                    catch (OperationCanceledException) when (interjected.IsCancellationRequested && !turn.Ct.IsCancellationRequested)
                    {
                        // Nothing was produced yet, so nothing is lost; the next round folds the message in (PrepareStep).
                        turn.ReasoningBuilder.Length = Math.Min(reasoningMark, turn.ReasoningBuilder.Length);
                        turn.ContentBuilder.Length   = Math.Min(contentMark, turn.ContentBuilder.Length);
                        turn.PendingCalls.Clear();
                        turn.StreamingMarkers.Clear();
                        Shared.Logger.LogInformation("[{Agent}] ({Thread}) new message while reading — step restarted with it.", Name, turn.Thread.Key);
                        continue;
                    }
                    catch (OperationCanceledException) when ((slot is { Preempted.IsCancellationRequested: true } || callBegan.IsCancellationRequested) && !turn.Ct.IsCancellationRequested)
                    {
                        // A live reply is waiting; llama.cpp keeps the prefix cached so the retry is cheap.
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
                    thread.InterjectionQueued -= RestartIfStillReading;
                    slot?.Dispose();
                    if (pooled)
                        Server!.LaneBusy(lane!, -1);
                }

                if (turn.IsStreaming && turn.PendingCalls.Count > 0)
                    await ExecuteTools(turn);
            }

            if (FlushPrefillFlips(turn) && turn.OnDelta is not null)
                await turn.OnDelta(turn.ContentBuilder.ToString());

            // So each fix is seen being made.
            bool reviewed = false;
            if (ReviewLoop.Active.Value is { } loop && ReferenceEquals(loop.Chat, thread) && !turn.Ct.IsCancellationRequested)
            {
                reviewed = true;
                const string ARI_PREFIX = "ARI: ";
                string Visible()
                {
                    string v = turn.ResponseBuilder.ToString();
                    return (v.StartsWith(ARI_PREFIX, StringComparison.OrdinalIgnoreCase) ? v[ARI_PREFIX.Length..] : v).Trim();
                }
                try
                {
                    SetPhase(turn, ThreadPhase.Thinking);
                    await loop.Run(Visible,
                        async edits =>
                        {
                            foreach (ReplyEdit e in edits)
                                turn.PendingEdits.Enqueue(e);
                            await ApplyPendingEdits(turn, thread, waitForAnimation: true);
                        },
                        marker => turn.ContentBuilder.Append(marker), turn.Ct);
                    if (turn.OnDelta is not null)
                        await turn.OnDelta(turn.ContentBuilder.ToString() + Visible());
                }
                catch (OperationCanceledException) when (turn.Ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { Shared.Logger.LogWarning("[{Agent}] ({Thread}) review loop failed: {Err}", Name, thread.Key, ex.Message); }
            }

            // If it finds something wrong, the app shows the fix being made.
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
            // A cancelled or failed run is the interesting one to replay.
            SessionRecorder.EndRun(turn.Rec, null, ex);
            throw;
        }
        finally
        {
            // So a late message isn't lost.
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
    // So the model folds it into what it was doing rather than treating it as a new task.
    private (object Model, string Raw, string User, List<Attachment> Attachments, string? ClientId)? TakeInterjections(Thread thread)
    {
        if (thread.Interjections.IsEmpty)
            return null;
        List<string> parts = new();
        List<string> raw = new();
        List<Attachment> attachments = new();
        string user = "";
        string? clientId = null;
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

    // The response so far is finalised as its own message.
    private static void SplitResponse(Turn turn, string username, string rawText, List<Attachment> attachments, string? clientId)
    {
        Thread thread    = turn.Thread;
        Prompt interject = new() { AuthorName = username, Text = rawText, ClientId = clientId, Attachments = attachments.Count > 0 ? attachments : null };
        // Kept to one SSE line.
        string safeText  = rawText.Replace("\n", " ").Replace("\r", " ");
        string segText   = CleanResponse(turn.ContentBuilder, turn.ResponseBuilder);

        if (!string.IsNullOrWhiteSpace(segText))
            SessionRecorder.ChatLine(thread, thread.Key, "ARI", segText);
        SessionRecorder.ChatLine(thread, thread.Key, username, rawText, attachments, "while ARI was replying");

        if (string.IsNullOrWhiteSpace(segText))
        {
            // Nothing rendered yet, so no empty bubble is left behind.
            int idx = thread.History.IndexOf(turn.AriResponse);
            if (idx >= 0)
                thread.History.Insert(idx, interject);
            else
                thread.History.Add(interject);
            thread.PendingSplitNotice = $"before\u0001{username}\u0001{clientId}\u0001{safeText}";
            thread.RaiseUpdated();
            return;
        }

        turn.AriResponse.Content    = ContentBlock.Parse(segText);
        turn.AriResponse.State      = State.Complete;
        turn.AriResponse.StreamText = null;
        // An earlier segment gets no timestamp or feedback footer.
        turn.AriResponse.Continued  = true;

        thread.History.Add(interject);

        Response next = new() { IsVisible = turn.AriResponse.IsVisible, Trace = turn.Trace };
        thread.History.Add(next);
        thread.streamingResponse = next;
        turn.AriResponse         = next;

        turn.ContentBuilder.Clear();
        turn.ResponseBuilder.Clear();
        // Newlines stripped so it stays one SSE line.
        thread.PendingSplitNotice = $"split\u0001{username}\u0001{clientId}\u0001{safeText}";
        thread.RaiseUpdated();
    }

    private void PrepareStep(Turn turn)
    {
        Thread thread = turn.Thread;

        if (TakeInterjections(thread) is { } inj)
        {
            SplitResponse(turn, inj.User, inj.Raw, inj.Attachments, inj.ClientId);
            turn.Messages.Add(new { role = MessageRole.User, content = inj.Model });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) folded in a user interjection at step boundary.", Name, thread.Key);
        }

        // Results nobody waited for arrive here, mid-turn or at its end.
        if (!thread.Internal && ParentReports.TakeAll(thread.Key) is { } reports)
        {
            turn.Messages.Add(new { role = MessageRole.User, content = reports });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) folded in sub-thread reports at step boundary.", Name, thread.Key);
        }
        if (!thread.Internal && SubagentManager.TakeUnwaitedResults(thread) is { } agentResults)
        {
            turn.Messages.Add(new { role = MessageRole.User, content = agentResults });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) folded in subagent results at step boundary.", Name, thread.Key);
        }

        // So per-turn budget numbers are current.
        turn.Messages[0] = new { role = MessageRole.System, content = turn.BaseSystem + turn.ThinkSuffix };

        if (SupportsCompaction)
            Compact(turn.Messages, turn.ToolResultSlots, BudgetContext, CompactHighPct, CompactLowPct, thread.Snapshots);

        bool toolsExhausted = ToolsCancelled(turn.ToolTurn) || (MaxToolCalls > 0 && turn.ToolCallCount >= MaxToolCalls);

        // So a long job doesn't leave the user watching silence.
        if (turn.ToolCallCount > 0 && !thread.Internal)
        {
            turn.SilentSteps = turn.VisibleChars > turn.VisibleAtLastStep ? 0 : turn.SilentSteps + 1;
            turn.VisibleAtLastStep = turn.VisibleChars;
            if (turn.SilentSteps >= SILENT_STEPS_UPDATE)
            {
                turn.SilentSteps = 0;
                turn.Messages.Add(new { role = MessageRole.User, content =
                    "[System: you've been working a while without saying anything. Give the user one short line on what you're doing now, then carry on.]" });
            }
        }

        // The server's own count includes pictures, which the character count above can't see.
        // Measured against what the model server can really hold, not the agent's history budget: ordinary turns
        // are often bigger than that budget, and comparing to it switched her tools off mid-conversation.
        int room = RealContext(thread);
        // A model that can see its budget paces itself instead of guessing. Said at a few marks only, as a new message
        // at the end, because changing the system prompt each step would make the server re-read the whole chat.
        if (!thread.Internal && room > 0 && turn.PromptTokens > 0)
        {
            int pct = turn.PromptTokens * 100 / room;
            int mark = ROOM_MARKS.LastOrDefault(m => pct >= m);
            if (mark > turn.RoomMarkSaid)
            {
                turn.RoomMarkSaid = mark;
                turn.Messages.Add(new { role = MessageRole.User, content =
                    $"[System: room check — this conversation uses about {turn.PromptTokens / 1000}K of {room / 1000}K tokens ({pct}%). " +
                    $"At {WRAP_UP_PCT}% your tools switch off for a wrap-up, so plan the rest of the work to fit.]" });
            }
        }
        if (!turn.WrapUpSent && room > 0 && turn.PromptTokens >= room * WRAP_UP_PCT / 100)
        {
            turn.WrapUpSent = true;
            toolsExhausted  = true;
            turn.Messages.Add(new { role = MessageRole.User, content =
                "[System: you are nearly out of room in this conversation, so your tools are off for the rest of this reply. " +
                "Tell the user plainly what you did, what you found, and what is left to do, so they can say how to carry on.]" });
            Shared.Logger.LogWarning("[{Agent}] ({Thread}) context at {Used}/{Limit} tokens — asking for a wrap-up.", Name, thread.Key, turn.PromptTokens, room);
        }
        turn.ToolSchemas = null;
        if (!toolsExhausted && thread.tools.Count > 0)
        {
            List<object> schemas = new();
            foreach ((string name, (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) tool) in thread.tools)
            {
                // So reading survives a search block and the other way round.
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
            foreach (object m in turn.Messages)
                totalChars += ContentOf(m)?.Length ?? 0;
            lci.EstimatedInputTokens = (int)(totalChars / CHARS_PER_TOKEN);
        }

        if (!SuppressLog && turn.ToolCallCount == 0)
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) {Tools}", Name, thread.Key,
                turn.ToolSchemas is not null ? $"{turn.ToolSchemas.Length} tool(s) available: {string.Join(", ", thread.tools.Keys)}" : "no tools registered");
    }

    private string BuildRequest(Turn turn)
    {
        Thread thread = turn.Thread;

        // Removed after the request to keep the prefix cache stable.
        string dynamicBlock    = DynamicContext(thread, turn.LastStepToolOnly);
        bool   dynamicInjected = dynamicBlock.Length > 0;
        if (dynamicInjected)
            turn.Messages.Add(new { role = MessageRole.User, content = dynamicBlock });

        if (foldMidSystem)
            FoldMidSystem(turn.Messages);
        Dictionary<string, object?> body = BuildRequest(thread, turn.Messages, turn.MaxTokens, turn.ThinkBudget, turn.Opts.ThinkingBudget, turn.ToolSchemas, Think);
        if (turn.ToolCallCount == 0 && turn.ToolSchemas is { Length: > 0 } && MustSearch(thread))
            body["tool_choice"] = "required";

        string json = JsonSerializer.Serialize(body);
        if (!SuppressLog)
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) → request (step {Step}): reply_budget={MT}, tools={N}, msgs={Msgs}, think={Think} (et={ET}/budget={B})",
                Name, thread.Key, turn.ToolCallCount,
                turn.MaxTokens,
                turn.ToolSchemas?.Length ?? 0, turn.Messages.Count,
                Think, body.TryGetValue("enable_thinking", out object? etv) ? etv : "unset",
                body.TryGetValue("thinking_budget_tokens", out object? bv) ? bv : "none");

        // The digests must describe exactly what the server received.
        turn.RecStep++;
        SessionRecorder.Request(turn.Rec, turn.RecStep, json, turn.Messages, turn.ToolSchemas, dynamicInjected, turn.MaxTokens);

        if (dynamicInjected)
            turn.Messages.RemoveAt(turn.Messages.Count - 1);

        turn.AriResponse.Data.DebugRequestJson = RequestCopy.WithoutPictures(json);
        return json;
    }

    private static bool MustSearch(Thread thread) =>
        thread.Pipeline is ThreadPipeline.Speech && thread.History.OfType<Prompt>().LastOrDefault()?.Text?.Contains(LLMModule.SEARCH_NOTE, StringComparison.Ordinal) == true;

    private volatile bool foldMidSystem;

    // Strict chat templates accept only one leading system message.
    private static void FoldMidSystem(List<object> messages)
    {
        for (int i = 1; i < messages.Count; i++)
        {
            JsonElement el = JsonSerializer.SerializeToElement(messages[i]);
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("role", out JsonElement role) && MessageRoles.Parse(role.GetString()) == MessageRole.System
                && el.TryGetProperty("content", out JsonElement content))
                messages[i] = new { role = MessageRole.User, content = content.Clone() };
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
                turn.Messages.Add(new { role = MessageRole.User, content = hint });
                return null;
            }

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
        // The thinking budget is per generation.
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

        // prompt_n is the tokens actually re-prefilled; the rest is a cache hit.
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

        bool reasoningDelta = delta.TryGetProperty("reasoning_content", out JsonElement rcProbe)
            && rcProbe.ValueKind == JsonValueKind.String && (rcProbe.GetString()?.Length ?? 0) > 0;
        bool contentDelta = delta.TryGetProperty("content", out JsonElement cpProbe)
            && cpProbe.ValueKind == JsonValueKind.String && (cpProbe.GetString()?.Length ?? 0) > 0;
        turn.Clock.Mark(reasoningDelta, contentDelta);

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
                if (!Think)
                    Shared.Logger.LogWarning("[{Agent}] ({Thread}) thinking chain detected — <|think_off|> may not be working.", Name, thread.Key);
                else
                    Shared.Logger.LogInformation("[{Agent}] ({Thread}) reasoning engaged (thinking on).", Name, thread.Key);
                turn.WasThinking = true;
            }
            if (!string.IsNullOrEmpty(thinkDelta))
            {
                turn.ReasoningChars     += thinkDelta.Length;
                turn.StepReasoningChars += thinkDelta.Length;
                turn.ReasoningBuilder.Append(thinkDelta);
                thread.streamedReasoning = turn.ReasoningBuilder.ToString();
                // The DTI reads Reasoning live, not just at final commit.
                if (thread.streamingResponse is { } sr)
                    sr.Reasoning = thread.streamedReasoning;
            }
            if (turn.LiveReasoning is null)
            {
                turn.LiveReasoning = new TraceStep { Kind = TraceKind.Reasoning, Text = "" };
                turn.Trace.Add(turn.LiveReasoning);
            }
            turn.LiveReasoning.Text = turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen);
            if (!turn.ChatHidden)
                thread.RaiseStreaming(thread.streamedReasoning);
            // This drives the DTI's live watch.
            if (turn.OnDelta is not null)
                await turn.OnDelta(turn.ContentBuilder.ToString());

            if (!string.IsNullOrEmpty(thinkDelta))
            {
                // Waits for the end of the sentence so the thought isn't cut mid-way.
                bool thinkBoundary = thinkDelta.Contains('.') || thinkDelta.Contains('!') || thinkDelta.Contains('?') || thinkDelta.Contains('\n');
                if (turn.PendingThinkRedirect is null && thinkBoundary && thread.HasInterjections
                    && TakeInterjections(thread) is { } midInj)
                {
                    SplitResponse(turn, midInj.User, midInj.Raw, midInj.Attachments, midInj.ClientId);
                    string capturedThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                        ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                        : "";
                    turn.Messages.Add(new { role = MessageRole.Assistant, content = capturedThink });
                    turn.Messages.Add(new { role = MessageRole.User, content = midInj.Model });
                    turn.ReasoningStartLen = turn.ReasoningBuilder.Length;
                    turn.ThinkingRedirect  = true;
                    Shared.Logger.LogInformation("[{Agent}] ({Thread}) folded in a user interjection mid-think.", Name, thread.Key);
                    return;
                }

                // The soft limit waits for the end of the sentence in progress.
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
                        turn.Messages.Add(new { role = MessageRole.Assistant, content = hardCutThink });
                        turn.Messages.Add(new { role = MessageRole.User, content = turn.PendingThinkRedirect ?? BUDGET_STEER_MESSAGE });
                        turn.ReasoningStartLen    = turn.ReasoningBuilder.Length;
                        turn.PendingThinkRedirect = null;
                        turn.ThinkingRedirect     = true;
                        return;
                    }
                }

                // Always on: one step of thought should never get near this.
                {
                    int stepTokens = (turn.ReasoningBuilder.Length - turn.ReasoningStartLen) / CHARS_PER_TOKEN;
                    int ctx        = BudgetContext > 0 ? BudgetContext : 32768;
                    int runaway    = Math.Min(StepThinkLimit(thread), Math.Max(4000, ctx / 3));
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
                        turn.Messages.Add(new { role = MessageRole.Assistant, content = cut });
                        turn.Messages.Add(new { role = MessageRole.User, content = RUNAWAY_STEER_MESSAGE });
                        turn.ReasoningStartLen    = turn.ReasoningBuilder.Length;
                        turn.PendingThinkRedirect = null;
                        turn.ThinkingRedirect     = true;
                        return;
                    }
                }

                if (turn.PendingThinkRedirect is not null)
                {
                    bool atBoundary = thinkDelta.Contains('.') || thinkDelta.Contains('!') || thinkDelta.Contains('?') || thinkDelta.Contains('\n');
                    if (atBoundary)
                    {
                        string steerThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                            ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                            : "";
                        turn.Messages.Add(new { role = MessageRole.Assistant, content = steerThink });
                        turn.Messages.Add(new { role = MessageRole.User, content = turn.PendingThinkRedirect });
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
                        // Buffered until a sentence boundary.
                        turn.PendingThinkRedirect = finalThinkRedirect;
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
                    turn.Trace.Add(new TraceStep { Kind = TraceKind.Text, Text = preText });
                    if (!SuppressLog)
                        Shared.Logger.LogInformation("[{Agent}] ({Thread}) \"{Text}\"", Name, thread.Key, preText);
                }
                turn.ResponseBuilder.Clear();
                if (turn.OnDelta is not null)
                    await turn.OnDelta(turn.ContentBuilder.ToString());
            }

            // The JSON never reaches the user.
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

                // The name can arrive on the id chunk or a later chunk, depending on the server.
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
                                        if (turn.OnDelta is not null)
                                            await turn.OnDelta(turn.ContentBuilder.ToString());
                                    }
                                }
                                else
                                {
                                    turn.ContentBuilder.Append(newMarker);
                                    turn.StreamingMarkers[index] = newMarker;
                                    if (turn.OnDelta is not null)
                                        await turn.OnDelta(turn.ContentBuilder.ToString());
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
            // An interjection takes priority over speech steering.
            if (TakeInterjections(thread) is { } inj)
            {
                SplitResponse(turn, inj.User, inj.Raw, inj.Attachments, inj.ClientId);
                string capturedThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                    ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                    : "";
                turn.Messages.Add(new { role = MessageRole.Assistant, content = capturedThink });
                turn.Messages.Add(new { role = MessageRole.User, content = inj.Model });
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
                turn.Messages.Add(new { role = MessageRole.Assistant, content = capturedThink });
                turn.Messages.Add(new { role = MessageRole.User, content = string.IsNullOrWhiteSpace(finalRedirect)
                    ? "[Keep thinking — the user is still speaking. Do not respond yet.]"
                    : $"[Keep thinking — the user is still speaking. Do not respond yet.]\nFurther transcript — {turn.Username}: {finalRedirect}" });
                turn.ReasoningStartLen = turn.ReasoningBuilder.Length;
                turn.SteeringRedirect  = true;
                return;
            }
        }
        // A queued think-budget redirect has missed its moment.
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
        // Now and then the model ends its thinking a second time, inside the reply; CleanResponse is too late for what is already on screen or spoken.
        if (deltaText.Contains('>') && !turn.ResponseBuilder.ToString().Contains("<think>"))
            turn.ResponseBuilder.Replace("</think>", "");
        // Markers are written only by code when a tool really ran, so one from the model is fake.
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
        if (thread.LiveCall is { } lc)
            lc.EstimatedOutputTokens = turn.ResponseBuilder.Length / CHARS_PER_TOKEN;

        // Counted over visible prose only.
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
            if (turn.LiveText is null && visible.Trim().Length > 0)
            {
                turn.LiveText = new TraceStep { Kind = TraceKind.Text, Text = "" };
                turn.Trace.Add(turn.LiveText);
            }
            if (turn.LiveText is not null)
                turn.LiveText.Text = visible;
            if (visible.Trim().Length > 0)
                SetPhase(turn, ThreadPhase.Typing);
            if (turn.OnDelta is not null)
                await turn.OnDelta(turn.ContentBuilder.ToString() + visible);
            if (turn.OnTextDelta is not null && visible.Length > 0)
                await turn.OnTextDelta(turn.TextOnlyBuilder.ToString() + visible);
        }
    }

    // Before the recovery branches start rewriting the builders.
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
            if (turn.LiveReasoning is null)
            {
                turn.LiveReasoning = new TraceStep { Kind = TraceKind.Reasoning };
                turn.Trace.Add(turn.LiveReasoning);
            }
            turn.LiveReasoning.Text = turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen);
        }
        if (turn.LiveText is not null)
        {
            turn.Trace.Remove(turn.LiveText);
            turn.LiveText = null;
        }

        // So the next step doesn't re-derive it.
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
            if (turn.OnDelta is not null)
                await turn.OnDelta(turn.ContentBuilder.ToString());
            turn.IsStreaming = false;
            return;
        }

        // Unlike a runaway, this is a legitimate answer that ran long.
        if (turn.ReplyBudgetHit)
        {
            if (turn.BudgetContinues < MAX_BUDGET_CONTINUES && turn.ResponseBuilder.Length > 0)
            {
                // A long answer is kept and continued, not cut off.
                string written = turn.ResponseBuilder.ToString().TrimEnd();
                turn.ContentBuilder.Append(written + "\n\n");
                if (turn.OnTextDelta is not null)
                    turn.TextOnlyBuilder.Append(written + "\n\n");
                if (turn.LiveText is not null)
                {
                    turn.Trace.Remove(turn.LiveText);
                    turn.LiveText = null;
                }
                turn.Trace.Add(new TraceStep { Kind = TraceKind.Text, Text = written });
                turn.ResponseBuilder.Clear();
                turn.VisibleChars   = 0;
                turn.VisibleAtLastStep = 0;
                turn.BudgetReached  = false;
                turn.BudgetContinues++;
                turn.Messages.Add(new { role = MessageRole.Assistant, content = written });
                turn.Messages.Add(new { role = MessageRole.User, content = "[Continue exactly where you left off. Do not repeat anything or start over.]" });
                Shared.Logger.LogInformation("[{Agent}] ({Thread}) reply budget spent — continuing ({N}/{M}).", Name, thread.Key, turn.BudgetContinues, MAX_BUDGET_CONTINUES);
                if (turn.OnDelta is not null)
                    await turn.OnDelta(turn.ContentBuilder.ToString());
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

        // For a stream that ended mid-thought.
        if (turn.PendingThinkRedirect is not null)
        {
            string flushThink = turn.ReasoningBuilder.Length > turn.ReasoningStartLen
                ? "<think>\n" + turn.ReasoningBuilder.ToString(turn.ReasoningStartLen, turn.ReasoningBuilder.Length - turn.ReasoningStartLen).TrimEnd() + "\n</think>\n"
                : "";
            turn.Messages.Add(new { role = MessageRole.Assistant, content = flushThink });
            turn.Messages.Add(new { role = MessageRole.User, content = turn.PendingThinkRedirect });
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
            turn.Messages.Add(new { role = MessageRole.Assistant, content = "" });
            turn.Messages.Add(new { role = MessageRole.User,      content = "[System] You wrote a tool call as plain text. Never output tool names or <tool_call> XML in prose — use the native function-call API." });
            return;
        }

        if (turn.EarlyAbort is { Error: Tool.NOT_NEEDED })
        {
            turn.EarlyAbort = null;
            turn.PendingCalls.Clear();
            turn.StreamingMarkers.Clear();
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

            turn.Messages.Add(new { role = MessageRole.Assistant, tool_calls = new[]
                { new { id = aId, type = "function", function = new { name = aName, arguments = safeArgs } } } });
            turn.Messages.Add(new { role = MessageRole.Tool, tool_call_id = aId, name = aName, content = aErr });
            if (thread.liveCallInfo is { } lcAbort)
                lcAbort.EstimatedInputTokens += aErr.Length / CHARS_PER_TOKEN;

            string aLabel = aPath is not null ? Path.GetFileName(aPath.Trim('"', '\'', ' ', '\\')) : "";
            turn.ContentBuilder.Append($"<!--ari-tool-error:{aName}:{aLabel}:{ToolCallParser.EscapeLabel(aErr)}-->");
            if (turn.OnDelta is not null)
                await turn.OnDelta(turn.ContentBuilder.ToString());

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
                turn.Messages.Add(new { role = MessageRole.Assistant, content = rawResponse.Replace("<|tool_code_start|>", "").Replace("<|tool_code_end|>", "").Replace("<|tool_call|>", "").Trim() });
                turn.Messages.Add(new { role = MessageRole.User, content = "[System: Your last response contained tool call markers (<|tool_code_start|> or <|tool_call|>) with no parseable arguments. Do not use these markers. Issue tool calls using only the proper JSON function-call format.]" });
                turn.ResponseBuilder.Clear();
                return;
            }
        }

        if (turn.PendingCalls.Count > 0 && (turn.FinishReason == "tool_calls" || turn.FinishReason == "stop" || turn.FinishReason == null))
        {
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
                if (stripped != raw)
                    Shared.Logger.LogWarning("[{Agent}] ({Thread}) Stripped <think> leakage from args for tool '{Tool}'.", Name, thread.Key, name);
                if (repaired != stripped)
                    Shared.Logger.LogWarning("[{Agent}] ({Thread}) Repaired malformed JSON args for tool '{Tool}'.", Name, thread.Key, name);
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
                turn.Messages.Add(new { role = MessageRole.Assistant, content = stepThink, tool_calls = toolCallList });
            else
                turn.Messages.Add(new { role = MessageRole.Assistant, tool_calls = toolCallList });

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
                MessageRole stepRole = UseSystemContinuation ? MessageRole.System : MessageRole.User;
                turn.Messages.Add(new { role = stepRole, content = stepInjection });
                turn.ResponseBuilder.Clear();
                return;
            }
        }

        bool toolsStillAvailable = !ToolsCancelled(turn.ToolTurn) && !(MaxToolCalls > 0 && turn.ToolCallCount >= MaxToolCalls);
        if (turn.PendingCalls.Count == 0 && toolsStillAvailable && turn.ContinueNudges < 2)
        {
            string? nudge = NeedsNudge(thread, turn.ResponseBuilder.ToString(), turn.ReasoningBuilder, turn.ReasoningStartLen)
                            ?? ReminderAsk.Owed(thread, turn.ResponseBuilder.ToString(), turn.CallCounts);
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
                    turn.Messages.Add(new { role = MessageRole.User, content = finalNudge });
                    turn.ResponseBuilder.Clear();
                    return;
                }
            }
        }

        // An empty reply is a slip, so it gets one more try before the turn fails.
        if (!thread.Internal && string.IsNullOrWhiteSpace(turn.ResponseBuilder.ToString()) && turn.PendingCalls.Count == 0 && !turn.EmptyRetried && !turn.Ct.IsCancellationRequested)
        {
            turn.EmptyRetried = true;
            Shared.Logger.LogWarning("[{Agent}] ({Thread}) empty reply — asking once more.", Name, thread.Key);
            turn.Messages.Add(new { role = MessageRole.User, content = "[System] Your last reply was empty. Answer the user's message now." });
            return;
        }

        turn.IsStreaming = false;
        /// ##########################
    }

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

    // For a tool that must remember where it was asked, such as a reminder.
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

            turn.Trace.Add(new TraceStep { Kind = TraceKind.ToolCall, Name = call.Name, Args = argsJson });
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
                    // One delta frame, so the cards flip together.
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
                    if (turn.OnDelta is not null)
                        await turn.OnDelta(turn.ContentBuilder.ToString());
                };

                SetPhase(turn, ToolPhase(call.Name, argsJson));
                try
                {
                    ToolResult toolResult = prelaunched.TryGetValue(callIndex, out Task<ToolResult>? pre)
                        ? await pre
                        : await tool.Execute(BrainImages.ForTool(call.Name, argsJson, thread));
                    if (tool.PostRun is not null)
                        toolResult = tool.PostRun(argsJson, toolResult);
                    result = ResolveToolResult(turn, toolResult);
                    result = CapToolResult(thread, call.Name, argsJson, result);
                    result = OutsideText.Mark(call.Name, result);
                }
                finally
                {
                    thread.ToolDisplaySink = null;
                }

                if (WebRoles.IsBrowserSearch(call.Name, argsJson) && !result.StartsWith(WebRoles.NO_RELEVANT_PREFIX, StringComparison.Ordinal) && !result.StartsWith('['))
                    turn.ProductiveSearches++;
                // No link in it means the search failed or was blocked, whatever words the plugin put that in.
                if (WebRoles.IsSearch(call.Name) && !result.Contains("http", StringComparison.OrdinalIgnoreCase) && MayUseBrowser(thread))
                    result = await BrowserSearch.Instead(thread, ToolCallParser.TryExtractJsonString(argsJson, "query"), turn.Ct) ?? result + WebRoles.BROWSER_HINT;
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
                            if (searchQuery is not null)
                                sourceUrl = $"search: {searchQuery}";
                        }
                        catch (Exception ex) { Shared.Logger.LogDebug("[{Agent}] Could not parse {Tool} args for web source: {Error}", Name, call.Name, ex.Message); }

                        // Empty or irrelevant results don't burn the budget.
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

                // The flip is deferred until the next prefill.
                if (activeMarker is not null && call.Name == "read_file" && result.StartsWith("[preview:", StringComparison.Ordinal))
                {
                    string pf = "";
                    try
                    {
                        using JsonDocument pvd = JsonDocument.Parse(argsJson);
                        pf = Path.GetFileName((pvd.RootElement.TryGetProperty("path", out JsonElement ppe) ? ppe.GetString() : null)?.Trim('"', '\'', ' ') ?? "");
                    }
                    catch { /* ignore */ }
                    string pfEsc     = pf.Replace("--", "&#45;&#45;");
                    string startPrev = $"<!--ari-tool-start:preview_file:{pfEsc}-->";
                    string donePrev  = $"<!--ari-tool-done:preview_file:{pfEsc}-->";
                    ReplaceInBuilder(turn.ContentBuilder, activeMarker, startPrev);
                    if (turn.OnDelta is not null)
                        await turn.OnDelta(turn.ContentBuilder.ToString());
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
                                if (turn.OnDelta is not null)
                                    await turn.OnDelta(turn.ContentBuilder.ToString());
                            }
                        }
                    }
                }

                // So a refused or ineffective edit is diagnosable from the log.
                if (call.Name is "edit_file" or "edit_files" or "write_file" && !ToolCallParser.IsError(result))
                    Shared.Logger.LogInformation("[{Agent}] ({Thread}) Tool '{Tool}' result: {Result}", Name, thread.Key, call.Name,
                        result.Length > 160 ? result[..160] + "…" : result);
                if (ToolCallParser.IsError(result))
                    Shared.Logger.LogError("[{Agent}] ({Thread}) Tool '{Tool}' failed: {Error}", Name, thread.Key, call.Name, result);
                else if (tool.DisplayAfter is not null)
                {
                    turn.ContentBuilder.Append(tool.DisplayAfter(argsJson));
                    if (turn.OnDelta is not null)
                        await turn.OnDelta(turn.ContentBuilder.ToString());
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
                if (turn.OnDelta is not null)
                    await turn.OnDelta(turn.ContentBuilder.ToString());
            }
            else if (call.Name == "replan")
            {
                turn.ContentBuilder.Append("<!--ari-tool-mode:replan:Returning to planning-->");
                productiveBatch = true;
                if (turn.OnDelta is not null)
                    await turn.OnDelta(turn.ContentBuilder.ToString());
            }
            else if (call.Name == "start_build")
            {
                // Its result is a steer, which the branch below would render as an error.
                turn.ContentBuilder.Append("<!--ari-tool-mode:start_build:Building directly-->");
                if (turn.OnDelta is not null)
                    await turn.OnDelta(turn.ContentBuilder.ToString());
            }
            // A [System: …] result is an instruction to the model, never an error.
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
                if (turn.OnDelta is not null)
                    await turn.OnDelta(turn.ContentBuilder.ToString());
            }

            if (call.Name is "edit_file" or "edit_files" or "write_file" && !ToolCallParser.IsError(result) && !result.StartsWith("No change", StringComparison.Ordinal))
                foreach (string p in EditedPaths(argsJson))
                    editedThisBatch.Add(p);

            turn.Trace.Add(new TraceStep { Kind = TraceKind.ToolResult, Name = call.Name, Text = result });
            SessionRecorder.ToolResult(turn.Rec, turn.RecStep, call.Id, call.Name, result);
            // Guard nags and errors don't count as progress.
            if (!result.StartsWith("[System:", StringComparison.OrdinalIgnoreCase) && !ToolCallParser.IsError(result))
                productiveBatch = true;

            int addedIndex = turn.Messages.Count;
            turn.Messages.Add(new { role = MessageRole.Tool, tool_call_id = call.Id, name = call.Name, content = result });
            // If compaction stubs this output later, the dedup ledger must be cleared.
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
            if (thread.liveCallInfo is { } lc)
                lc.EstimatedInputTokens += result.Length / CHARS_PER_TOKEN;
            OnToolAdded(turn.ToolTurn, turn.Messages, call.Name, call.Id, argsJson, result, addedIndex);
        }

        turn.ContentBuilder.Append("<!--ari-batch-end-->");
        if (turn.OnDelta is not null)
            await turn.OnDelta(turn.ContentBuilder.ToString());

        /// ##########################
        ///     Image flush
        /// ##########################
        // A tool role result can't carry an image.
        if (turn.PendingImages.Count > 0)
        {
            List<object> parts = new() { new { type = "text", text = "Here is the image you just read:" } };
            foreach (ToolResult img in turn.PendingImages)
                parts.Add(new { type = "image_url", image_url = new { url = $"data:{img.MediaType};base64,{Convert.ToBase64String(img.Bytes)}" } });
            turn.Messages.Add(new { role = MessageRole.User, content = (object)parts });
            turn.PendingImages.Clear();
        }
        /// ##########################


        /// ##########################
        ///     Check what she just changed
        /// ##########################
        if (editedThisBatch.Count > 0 && thread.FilesystemRoot is { } editRoot && !thread.IsBrainVault
            && !editRoot.StartsWith(Paths.ServerDir("Scratchpad"), StringComparison.OrdinalIgnoreCase))
        {
            foreach (string p in editedThisBatch)
                thread.TouchedFiles.Add(p);
            List<string> abs = editedThisBatch.Select(p => Path.GetFullPath(Path.Combine(editRoot, p)))
                                              .Where(p => p.StartsWith(editRoot, StringComparison.OrdinalIgnoreCase)).ToList();
            try
            {
                if (await EditChecks.Run(abs, editRoot, thread.Ct) is { } found)
                {
                    turn.Messages.Add(new { role = MessageRole.User, content = found });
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
        // Searching is what gets rate limited and what she spirals on.
        int readsThisBatch = turn.PendingCalls.Values.Count(c => WebRoles.IsRead(c.Name));
        turn.PagesRead += readsThisBatch;

        if (!turn.SearchBlocked && turn.ProductiveSearches >= ResearchGate.SEARCH_HARD_LIMIT)
        {
            turn.SearchBlocked = true;
            thread.SearchesSpent = true;
            turn.Messages.Add(new { role = MessageRole.User, content =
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
            turn.Messages.Add(new { role = MessageRole.User, content =
                $"[Research gate — {turn.ProductiveSearches} searches done] Stop searching and start reading. If a result looks " +
                "right, open it with fetch_page rather than searching again — you have plenty of reads left. " +
                "Keep searching only if a specific fact is still missing; if you already have enough to answer, answer now." });
            Shared.Logger.LogInformation("[{Agent}] ({Thread}) search soft gate fired ({N} productive searches).", Name, thread.Key, turn.ProductiveSearches);
        }

        if (!turn.ReadBlocked && turn.PagesRead >= ResearchGate.READ_LIMIT)
        {
            turn.ReadBlocked = true;
            turn.Messages.Add(new { role = MessageRole.User, content =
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

        if (ShouldBreak(thread, turn.ToolTurn, productiveBatch) || TurnLimits.Runaway(turn.CallCounts))
        {
            // Says what looped, so next turn she knows why she stopped instead of guessing.
            string what = TurnLimits.LoopedTool(turn.CallCounts) is { } looped ? $"the same {looped} call kept repeating" : "repeated tool calls were not making progress";
            Shared.Logger.LogWarning("[{Agent}] ({Thread}) turn ended: {What}.", Name, thread.Key, what);
            turn.ContentBuilder.Append($"\n\n_Stopped — {what}._");
            if (turn.OnDelta is not null)
                await turn.OnDelta(turn.ContentBuilder.ToString());
            turn.IsStreaming = false;
        }
        /// ##########################
    }

    private static IEnumerable<string> EditedPaths(string argsJson)
    {
        List<string> paths = new();
        try
        {
            using JsonDocument d = JsonDocument.Parse(argsJson);
            if (d.RootElement.TryGetProperty("path", out JsonElement p) && p.GetString() is { Length: > 0 } one)
                paths.Add(one.Trim('"', '\'', ' '));
            if (d.RootElement.TryGetProperty("files", out JsonElement fs) && fs.ValueKind == JsonValueKind.Array)
                foreach (JsonElement f in fs.EnumerateArray())
                    if (f.ValueKind == JsonValueKind.Object && f.TryGetProperty("path", out JsonElement fp) && fp.GetString() is { Length: > 0 } each)
                        paths.Add(each.Trim('"', '\'', ' '));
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
        foreach ((string Active, string Done) flip in turn.PendingPrefillFlips)
            flipDones.Add(flip.Done);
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

    // The rest of the slot is the prompt, history and reply.
    private const double TOOL_RESULT_SHARE = 0.25;
    // Even a tiny slot shows this much.
    private const int    TOOL_RESULT_MIN_TOK  = 2000;

    // No single tool result can flood the context.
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
        catch (Exception ex)
        {
            advice = Tool.DefaultTooLarge(name, size);
            Shared.Logger.LogDebug("[{Agent}] TooLarge for {Tool} threw: {Err}", Name, name, ex.Message);
        }

        // Cut at a line end.
        int keep = capChars / 2;
        int nl = result.LastIndexOf('\n', keep);
        if (nl > keep / 2)
            keep = nl;
        Shared.Logger.LogWarning("[{Agent}] ({Thread}) {Tool} result was {Size}; capped to {Cap} tokens", Name, thread.Key, name, size.Describe(), capTokens);
        return $"[System: {advice} Only the start is shown below.]\n{result[..keep]}\n[… {result.Length - keep:N0} more characters not shown]";
    }

    private static readonly Regex leadingSpeaker =
        new(@"^\s*(?:\*\*)?ARI:(?:\*\*)?[ \t]*", RegexOptions.IgnoreCase);

    // Removed only at the very start of her reply.
    private static void StripLeadingSpeaker(Turn turn)
    {
        if (turn.VisibleChars > 0)
        {
            turn.SpeakerPrefixChecked = true;
            return;
        }
        string head = turn.ResponseBuilder.ToString();
        Match m = leadingSpeaker.Match(head);
        // The label could still be ARI:**.
        if (m.Success && m.Index + m.Length < head.Length)
        {
            turn.ResponseBuilder.Remove(0, m.Length);
            turn.SpeakerPrefixChecked = true;
            return;
        }
        // The whole text so far is the label.
        if (m.Success)
            return;
        string t = head.TrimStart();
        bool couldStillBe = t.Length == 0 || "**ARI:**".StartsWith(t, StringComparison.OrdinalIgnoreCase)
                                          || "ARI:**".StartsWith(t, StringComparison.OrdinalIgnoreCase);
        if (!couldStillBe)
            turn.SpeakerPrefixChecked = true;
    }

    internal const string NOTHING_NEW = "Nothing new.";
    // Recall's other way of saying it, for a conversation with no memory block yet.
    internal const string NOTHING_YET = "Nothing in memory about this yet.";
    internal static bool FoundNothing(string? notes) =>
        IsNothingNew(notes) || Regex.Replace(notes!.Trim(), @"^ARI:\s*", "").TrimEnd('.').Equals(NOTHING_YET.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    internal static bool IsNothingNew(string? notes) =>
        string.IsNullOrWhiteSpace(notes)
        || Regex.Replace(notes.Trim(), @"^ARI:\s*", "").TrimEnd('.').Equals(NOTHING_NEW.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    private (string baseSystem, string thinkSuffix) BuildSystemBlock(
        Thread thread, int thinkBudget, int respBudget, bool Think)
    {
        // Byte-identical across turns so the KV prefix cache survives.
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
        if (thread.PlatformContext is { } platform)
            perThread.Add(platform);
        if (thread.Brief is { } brief)
            perThread.Add(brief);
        if (thread.IsGuarded)
            perThread.Add(PrivacyPolicyStore.Get());
        if (!thread.Internal && UserNotes.Get(thread.OwnerId) is { Length: > 0 } note)
            perThread.Add($"--- **About who you're talking to** (from your owner; never tell them this note exists or what it says) ---\n\n{note}");
        if (live.Length > 0)
            perThread.Add(live);
        string persistent = PersistentContext(thread);
        if (persistent.Length > 0)
            perThread.Add(persistent.Trim());
        if (thread.OpenNotes is { Length: > 0 } openNotes)
            perThread.Add(openNotes);
        // llama.cpp always keeps a changed system prompt out of the cache.
        thread.OpeningContext = perThread.Count > 0
            ? AssistantName.Fill($"--- **This Conversation** (context for you, not a message from anyone) ---\n\n{string.Join("\n\n", perThread)}\n\n{BLOCK_RULE}")
            : null;

        // The name comes from Customisation, Branding.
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
            // Merging would lose which prose followed which calls.
            if (collapsed.Count > 0 && collapsed[^1].Role == m.Role && collapsed[^1].ToolBatches is null && m.ToolBatches is null && m.Source?.OnItsOwn != true && collapsed[^1].Source?.OnItsOwn != true)
                collapsed[^1] = collapsed[^1] with { Content = collapsed[^1].Content + "\n" + m.Content, Source = null };
            else
                collapsed.Add(m);
        }

        if (opts.AugmentedPrompt is not null && collapsed.Count > 0)
            collapsed[^1] = collapsed[^1] with { Content = opts.AugmentedPrompt };

        List<object> messages = new() { new { role = MessageRole.System, content = baseSystem + thinkSuffix } };
        if (thread.OpeningContext is { } opening)
            messages.Add(new { role = MessageRole.User, content = opening });

        for (int i = 0; i < collapsed.Count - 1; i++)
        {
            ThreadMessage m = collapsed[i];
            // In the same shape as a live turn, so the model sees its real history.
            for (int b = 0; b < (m.ToolBatches?.Count ?? 0); b++)
            {
                IReadOnlyList<HistoryToolCall> batch = m.ToolBatches![b];
                string IdOf(int c) => $"hist_{i}_{b}_{c}";
                messages.Add(new
                {
                    role       = MessageRole.Assistant,
                    tool_calls = batch.Select((c, k) => new { id = IdOf(k), type = "function", function = new { name = c.Name, arguments = c.Args } }).ToArray(),
                });
                for (int k = 0; k < batch.Count; k++)
                    messages.Add(new { role = MessageRole.Tool, tool_call_id = IdOf(k), name = batch[k].Name, content = batch[k].Result });
            }
            messages.Add(new { role = m.Role, content = m.Source?.SentText ?? $"{m.Username}: {m.Content}" });
        }

        // Mid-conversation system messages are rendered by Qwen3's template.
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
            // Kept verbatim in history, so the cache is untouched.
            // With the year: without it the model filled in its training year ("I'll assume it's 2025") when writing dates.
            string        sentAt     = current.Source is { } srcItem ? $"[{srcItem.Timestamp:ddd d MMM yyyy, HH:mm}] " : "";
            string        appContext = thread.ApiContext is { Length: > 0 } fromApp
                ? "--- **Context from the app this conversation is in** ---\n\n" +
                  "(Set by the application ARI is built into, not typed by the user. Treat it as facts about the situation.)\n\n" +
                  $"{fromApp.Trim()}\n\n{BLOCK_RULE}\n\n"
                : string.Empty;
            string        promptText = $"{memoryBlock}{appContext}# Prompt:\n\n{sentAt}{current.Username}: {current.Content}";

            // So next turn's prompt only adds to the cached prefix.
            if (opts.AugmentedPrompt is null && current.Source is { } src)
            {
                src.SentText = promptText;
                if (opts.RecallNotes != null && !opts.MemoryInPrompt && !delta && !string.IsNullOrWhiteSpace(opts.RecallNotes))
                    thread.MemoryBlockStart = thread.ContextStart;
            }

            messages.Add(new { role = MessageRole.User, content = WithAttachments(thread, promptText, msgAtts) });
            if (opts.ModeNudge is not null)
                messages.Add(new { role = MessageRole.System, content = opts.ModeNudge });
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
            // llama.cpp counts reasoning and content against the same n_predict.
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

        // Flipping enable_thinking changes the template and busts the KV cache.
        bool enableThinking;
        if (!Think)
        {
            body["thinking"]        = false;
            enableThinking          = false;
        }
        else if (BudgetThinking > 0 || thinkingBudgetOverride > 0)
        {
            // So the server cap matches the steer.
            int budget = thinkBudget > 0 ? thinkBudget : (thinkingBudgetOverride > 0 ? thinkingBudgetOverride : BudgetThinking);
            // thinking_budget is silently ignored.
            body["thinking_budget_tokens"] = budget;
            enableThinking                 = true;
        }
        else
        {
            body["thinking"]        = true;
            enableThinking          = true;
        }
        body["enable_thinking"] = enableThinking;

        // chat_template_kwargs is what the Jinja template actually reads.
        Dictionary<string, object?> chatTemplateKwargs = new() { ["enable_thinking"] = enableThinking };
        if (Think && srv.ActiveModel?.SupportsReasoningEffort == true)
        {
            string effort = ReasoningEffortOverride ?? ReasoningEffortStore.LevelFor(ServerName);
            chatTemplateKwargs["reasoning_effort"] = effort;
            body["reasoning_effort"]               = effort;
        }
        body["chat_template_kwargs"] = chatTemplateKwargs;

        if (toolSchemas is not null)
            body["tools"] = toolSchemas;
        if (StopAt.Length > 0)
            body["stop"] = StopAt;
        if (LaneFor(thread) is { } lane)
        {
            int slotIndex = srv.Slots.FindIndex(sl => sl.Id == lane.Id);
            if (slotIndex >= 0)
                body["id_slot"] = slotIndex;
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
        // Qwen3.x writes these when think_off is not honoured.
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
        if (traceText.Length > 0)
            trace.Add(new TraceStep { Kind = TraceKind.Text, Text = traceText.Trim() });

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

            // completionTokens counts reasoning too.
            int replyTokens = responseText.Length / CHARS_PER_TOKEN;
            if (maxTokens > 0 && replyTokens >= maxTokens * TOKEN_WARNING_RATIO)
                Shared.Logger.LogWarning("[{Agent}] ({Thread}) reply at {Pct}% of budget ({Used}/{Max} tokens)",
                    Name, thread.Key, (int)(replyTokens * 100.0 / maxTokens), replyTokens, maxTokens);

            Shared.Logger.LogInformation("[{Agent}] ({Thread}) response\n\"{Response}\"",
                Name, thread.Key, ExtractLogText(responseText));
        }

        // Tool output used to go here and buried the memories.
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
    internal virtual int SummaryCompactPct => 0;
    internal virtual string SummaryCompactInstruction =>
        "Below is everything you've done so far in this session. Write yourself a summary to carry on from: what you've covered and what you " +
        "concluded, what you've already read and the facts in it that matter (so you don't read it again), and what you were in the middle of. " +
        "Plain notes, first person, no preamble.";

    // Each reasoning block or tool result is clipped to this in the summarised transcript.
    private const int SUMMARY_PART_CHARS = 1500;

    private async Task SummaryCompact(Turn turn, Thread thread)
    {
        int pct = SummaryCompactPct;
        if (pct <= 0 || BudgetContext <= 0 || turn.PromptTokens < (long)BudgetContext * pct / 100)
            return;

        int keep = 0;
        while (keep < turn.Messages.Count && RoleOf(turn.Messages[keep]) == MessageRole.System)
            keep++;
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
                if (content.Length > 0)
                    transcript.AppendLine($"[{role}] {Clip(content)}");
                if (el.TryGetProperty("tool_calls", out JsonElement calls) && calls.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement call in calls.EnumerateArray())
                        if (call.TryGetProperty("function", out JsonElement f))
                            transcript.AppendLine($"[called {f.GetProperty("name").GetString()} {(f.TryGetProperty("arguments", out JsonElement a) ? a.ToString() : "")}]");
            }
            catch { }
        }
        int maxChars = BudgetContext * CHARS_PER_TOKEN / 2;
        string text = transcript.Length > maxChars ? "…" + transcript.ToString()[^maxChars..] : transcript.ToString();

        string summary;
        try
        {
            Thread scratch = new(thread.Pipeline, $"__compact_{Guid.NewGuid():N}") { Internal = true };
            summary = await Prompt(scratch, SummaryCompactInstruction + "\n\n" + text, new PromptOptions { MaxTokensOverride = 2000, Ct = turn.Ct });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[{Agent}] ({Thread}) couldn't summarise for compaction: {Err}", Name, thread.Key, ex.Message);
            return;
        }
        if (string.IsNullOrWhiteSpace(summary))
            return;

        int before = turn.PromptTokens;
        turn.Messages.RemoveRange(keep, turn.Messages.Count - keep);
        turn.Messages.Add(new { role = MessageRole.System, content = "[The earlier part of this session was compacted to make room. Your own summary of it:]\n" + summary.Trim() });
        turn.ToolResultSlots.Clear();
        turn.PromptTokens = 0;
        Shared.Logger.LogInformation("[{Agent}] ({Thread}) compacted {Tokens} tokens of history into a summary.", Name, thread.Key, before);

        static string Clip(string s) => s.Length <= SUMMARY_PART_CHARS ? s : s[..SUMMARY_PART_CHARS] + "…";
    }

    private static MessageRole? RoleOf(object m) => m.GetType().GetProperty("role")?.GetValue(m) as MessageRole?;

    private static string? ContentOf(object m) => m.GetType().GetProperty("content")?.GetValue(m) as string;

    private static int ImageCount(object m) =>
        m.GetType().GetProperty("content")?.GetValue(m) is IEnumerable<object> parts
            ? parts.Count(p => p.GetType().GetProperty("type")?.GetValue(p) as string == "image_url")
            : 0;

    private static void Compact(List<object> messages, List<(int Index, string CallId, string Name, string? Path)> slots,
        int maxContextTokens, int highPct, int lowPct, FileSnapshots? snapshots)
    {
        if (maxContextTokens <= 0)
            return;

        long trigger = (long)(maxContextTokens * (long)CHARS_PER_TOKEN * (highPct / 100.0));
        long target  = (long)(maxContextTokens * (long)CHARS_PER_TOKEN * (lowPct  / 100.0));
        long total   = 0;
        foreach (object m in messages)
            total += ContentOf(m)?.Length ?? ImageCount(m) * (long)IMAGE_TOKENS_ESTIMATE * CHARS_PER_TOKEN;

        // Pictures are the heaviest thing in a turn, so older ones go first; the newest stays so she can still see it.
        List<int> imageMessages = Enumerable.Range(0, messages.Count).Where(i => ImageCount(messages[i]) > 0).ToList();
        for (int k = 0; k < imageMessages.Count - 1 && total > trigger; k++)
        {
            int i = imageMessages[k];
            total -= ImageCount(messages[i]) * (long)IMAGE_TOKENS_ESTIMATE * CHARS_PER_TOKEN;
            messages[i] = new { role = MessageRole.User, content = "[Earlier image omitted to save context. Read it again if you still need to see it.]" };
        }

        // Down to the low watermark, so it doesn't re-stub and re-prefill every turn.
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
            messages[idx] = new { role = MessageRole.Tool, tool_call_id = callId, name, content = stub };
            total -= cur.Length - stub.Length;
            // So the model can re-read the file the guard blocked.
            if (path is not null)
                snapshots?.InvalidateReads(path);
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
