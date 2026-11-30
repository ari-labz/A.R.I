using System.Collections.Concurrent;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

/// <summary>Thread lifecycle (see Docs/Thread-Lifecycle-StateMachine). A thread may only be deleted
/// from <see cref="Dormant"/>, and Engram runs on entry to Dormant — so no thread with user content is
/// ever deleted without being processed first.
/// unread → dormant (proactive, 3h) · active → streaming (generating) → active → inactive (response
/// window) → dormant (1h) → deleted (1h). Any user activity before deletion flips the thread back to
/// active. While Streaming, Ari is emitting tokens directly into the thread's live response and clients
/// fast-poll to render each token.</summary>
public enum ThreadState { Unread, Active, Streaming, Inactive, Dormant, Deleted }

/// <summary>The pipeline a thread belongs to. Determines how its prompts are processed.</summary>
public enum ThreadPipeline { Dialogue, Code, Speech, Dream }

/// <summary>Where a thread's conversation lives, which decides how things reach the user (e.g. present_image
/// sends the image through the chat service instead of raising the app's image event). Set by whatever creates
/// the thread; defaults to Web.</summary>
public enum ThreadMedium { Web, Desktop, Channel }

/// <summary>Coding-pipeline state. Planning = explore/infer/propose (no edits); Development = execute the
/// approved plan (no exploration). Each phase feeds the agent a different system prompt and sampling.</summary>
public enum CodePhase { Planning, Development }

public class Thread
{
    // Lifecycle timing (see Docs/Thread-Lifecycle-StateMachine). Kept as named constants for now;
    // promote to config if these need tuning at runtime.
    private const int RESPONSE_WINDOW_FLOOR_MIN  = 5;   // active→inactive floor + no-data default (minutes)
    private const int RESPONSE_WINDOW_BUFFER_MIN = 5;   // safety buffer added to the average response time
    private const int UNREAD_GRACE_HOURS         = 3;   // proactive: wait this long for a first reply
    private const int INACTIVE_TO_DORMANT_MIN    = 5;   // inactive → dormant
    private const int DORMANT_TO_DELETE_MIN      = 60;  // dormant  → deleted
    private const int DELETE_RETRY_SEC           = 30;  // re-check cadence when Engram hasn't finished at delete time
    private const int DELETE_GATE_MAX_MIN        = 120; // hard cap on waiting for Engram — past this, delete (and free the scratchpad) anyway

    private readonly string threadKey;

    /// <summary>The pipeline this thread runs on.</summary>
    public ThreadPipeline Pipeline { get; }

    /// <summary>The pipeline graph this thread's replies run through; null is Default. Switching it changes the agents that
    /// build the next reply, and the thread pays one re-prefill when it does.</summary>
    public string? GraphId { get; set; }
    /// <summary>
    /// Whether this thread is kept off the flat user thread list (e.g. an internal worker or a
    /// Coder sub-thread). Note: "off the list" is NOT the same as "hidden" — sub-threads remain
    /// individually pollable and are surfaced live under their <see cref="Parent"/>.
    /// </summary>
    public bool Internal { get; init; }

    /// <summary>The thread that spawned this one (e.g. a CodeArchitect plan), or null for a top-level thread.</summary>
    public Thread? Parent { get; init; }

    /// <summary>True when this thread was spawned by another thread.</summary>
    public bool IsSubThread => Parent is not null;

    /// <summary>Human-readable label for a sub-thread (e.g. the atomic step it executes). Shown in the parent's live child overview.</summary>
    public string? Label { get; init; }

    /// <summary>Short (3-4 word) auto-generated title reflecting the conversation, refreshed by the Context agent each exchange. Null until the first update.</summary>
    public string? Title { get; set; }

    /// <summary>User-set title override. When set, the Context agent stops auto-renaming and the sidebar shows this instead of Title.</summary>
    public string? CustomTitle { get; set; }

    /// <summary>The code this thread is known by under its parent ("memory"), or null for a sub-thread that has none. A chat can have
    /// several sub-threads, and this is how a step finds its own again on the next message.</summary>
    public string? Code { get; init; }

    /// <summary>The agent this keyed sub-thread belongs to. Only that agent may use it: a sub-thread called "memory" can't be picked
    /// up by some other agent that happens to ask for the same code.</summary>
    public string? OwnerAgent { get; init; }

    /// <summary>Replay this thread's past tool calls and what they returned, as a chat does. Background threads keep prose only to stay
    /// small; a step's own sub-thread needs its reading kept, because remembering what it read is the point.</summary>
    internal bool KeepToolHistory { get; init; }

    /// <summary>Replay those tool calls exactly as they ran, results in full, instead of stubbed: a step's own sub-thread, so the notes
    /// Recall read on earlier messages are still open on the next one and it doesn't read them again.</summary>
    internal bool KeepToolResults { get; init; }

    /// <summary>Only one run at a time uses a sub-thread, so a new message waits for a cancelled run to finish unwinding.</summary>
    internal readonly SemaphoreSlim RunLock = new(1, 1);

    /// <summary>How many of the parent chat's messages this sub-thread has already been told about.</summary>
    internal int LastChatCount;

    /// <summary>The turn Recall was already asked to write up its reading in, so it's asked only once.</summary>
    internal Response? WriteUpAsked;

    /// <summary>True if <paramref name="text"/> is in front of the model on this thread right now: in the opening context, in this turn's
    /// tool results, or (for a thread that keeps its tool results) in an earlier turn's still inside the window.</summary>
    internal bool HasInView(string text)
    {
        if (text.Trim().Length == 0)
            return false;
        if (OpeningContext?.Contains(text, StringComparison.Ordinal) == true)
            return true;
        for (int i = Math.Min(contextStartIndex, History.Count); i < History.Count; i++)
        {
            if (History[i] is not Response { Trace: { } trace } response) continue;
            if (!KeepToolResults && response != streamingResponse)
                continue;
            foreach (TraceStep step in trace.ToList())
                if (step.Kind == "tool_result" && step.Text?.Contains(text, StringComparison.Ordinal) == true)
                    return true;
        }
        return false;
    }

    private readonly List<Thread> children = new();

    /// <summary>The sub-thread with this code, made by <paramref name="create"/> the first time. Throws if the code already belongs to a
    /// different agent.</summary>
    internal Thread GetOrCreateChild(string code, string ownerAgent, Func<Thread> create)
    {
        lock (children)
        {
            Thread? existing = children.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (!string.Equals(existing.OwnerAgent, ownerAgent, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"The sub-thread '{code}' belongs to {existing.OwnerAgent}, so {ownerAgent} can't use it. Give it its own code.");
                return existing;
            }
            Thread child = create();
            children.Add(child);
            Updated?.Invoke();
            return child;
        }
    }

    /// <summary>The sub-thread with this code, if there is one.</summary>
    public Thread? FindChild(string code) { lock (children) { return children.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase)); } }


    /// <summary>
    /// Sub-threads this thread has spawned (e.g. per-step Coder executors under a CodeArchitect plan).
    /// Ownership + introspection only — orchestration logic lives in the agent, not here.
    /// </summary>
    public IReadOnlyList<Thread> Children
    {
        get { lock (children) { return children.ToList().AsReadOnly(); } }
    }

    internal void AddChild(Thread child)
    {
        lock (children) { children.Add(child); }
        Updated?.Invoke();
    }

    /// <summary>
    /// File names (basename) whose current content was supplied to this thread up-front (e.g. a Coder step
    /// seeded with the located range by the CodeArchitect). The Coder's "edit before read" precheck treats
    /// these as already-read, so it can edit directly from the seed without a redundant exploratory read.
    /// </summary>
    public readonly HashSet<string> PreReadPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Plan→confirm→execute gate: true while the CodeArchitect has presented a plain-English plan and
    /// is waiting for the user to approve (or adjust) it. The plan prose itself lives in History; this is just
    /// the "a plan is on the table" flag. Cleared once the approved plan is formalised into tasks and executed.</summary>
    public bool AwaitingPlanApproval;

    /// <summary>Coding-pipeline state machine. Planning: explore/infer/propose, no edit tools. Development:
    /// execute the approved plan, no exploration. The phase selects the agent's system prompt AND sampling
    /// per turn (see Agent.Phases), and the Planning→Development transition is the context-pruning point.
    /// Entry state is Planning; the model moves it via dev_mode / planning_mode after presenting a plan.</summary>
    public CodePhase Phase = CodePhase.Planning;

    /// <summary>The self-contained handoff the architect writes when it calls dev_mode: the plan + the exact
    /// file contracts Development needs (fields, signatures, patterns). Tool-result cards do NOT persist across
    /// turns (only prose does), so the working set would vanish at the Planning→Development boundary and force
    /// re-reads — this payload carries it forward as text. Injected into every Development turn's prompt.</summary>
    public string? HandoffPayload;

    /// <summary>A plan is on the table awaiting the user's verdict (set by plan_proposed, which force-ends the
    /// planning turn). On the next turn CodePipeline reads the user's verdict: approve → Development (with the
    /// captured HandoffPayload); anything else → back to Planning to revise.</summary>
    public bool PlanProposed;

    /// <summary>This planning turn is a REVISION of a plan the user just amended (set by CodePipeline when a
    /// proposed plan gets feedback instead of approval). CodeArchitect uses it to hard-steer the turn to end
    /// with a fresh plan_proposed.</summary>
    public bool RevisingPlan;

    /// <summary>Safe mode: a persistent, edit-blocking overlay driven by the user's safety toggle — ORTHOGONAL
    /// to <see cref="Phase"/> (it is NOT planning mode). While set, every file-mutating tool bounces at the
    /// tool layer regardless of phase, so Ari can reason, explore, and even decide to build, but cannot touch
    /// files. Mirrors the toggle on each send and clears automatically when the user approves a plan (the point
    /// at which they've said "go"). See Coder.OnToolCall and CodePipeline.Run.</summary>
    public bool SafeMode;

    /// <summary>Set by plan_proposed / replan to force the current turn to end after this tool batch (a clean
    /// phase boundary), read by CodeArchitect.ShouldBreak.</summary>
    public bool EndTurnNow;

    /// <summary>Files the architect has edited/written this turn (populated by the edit tools via OnToolResult).
    /// build_project builds the projects containing these. Replaces the old spawn_coder-populated set now that
    /// the architect edits directly instead of dispatching a Coder.</summary>
    public readonly HashSet<string> TouchedFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The root of the filesystem this thread operates on — a bound project (persistent), a
    /// scratchpad (ephemeral, deleted with the thread; see create_scratchpad), or the brain vault. Set by
    /// whichever agent/tool knows it (Coder.RunLoop, MemoryAgent.RegisterTools, CreateScratchpad). Null means
    /// the thread has no filesystem yet, so the file tools (read/write/edit/git/build) don't resolve — a
    /// scratchpad or project gives it one. ToolFactories reads this for ANY agent's request_tools call;
    /// availability depends on this state, not on which agent is asking (no per-agent allowlist).</summary>
    internal string? FilesystemRoot { get; set; }
    // Created on first use: a chat that isn't a Code thread had none, so its reads were never recorded and edit_file
    // refused every file with "read it first", however often she had.
    private FileSnapshots? snapshots;
    internal FileSnapshots? Snapshots { get => snapshots ??= new FileSnapshots { History = Internal ? null : Edits }; set => snapshots = value; }
    private EditHistory? edits;
    /// <summary>Undo for this conversation's file changes, grouped by reply (revert_edits).</summary>
    internal EditHistory Edits => edits ??= new EditHistory(Path.Combine(Paths.ServerDir("EditHistory"), threadKey));
    internal bool IsBrainVault { get; set; }
    internal bool IsRemoteProject { get; set; }
    /// <summary>A desktop app has joined this conversation at some point. From then on its commands belong on that machine,
    /// even while the conversation is open on the web or a phone.</summary>
    internal bool DesktopBound { get; set; }
    /// <summary>The desktop app is connected to this conversation right now (its run_command and file tools are registered).</summary>
    internal bool DesktopConnected { get; set; }
    internal CancellationToken Ct { get; set; }

    /// <summary>Monotonic user-turn counter, incremented by the pipeline at the start of each user request.
    /// Client-side tool guardrails (e.g. the read-dedup "already read" short-circuit) scope their state to the
    /// current turn via this: content read in an earlier turn may have been condensed out of the model's
    /// context, so "you already read this — scroll up" is only ever safe within the same turn.</summary>
    public int TurnSerial;

    /// <summary>Set by the client WebSocket layer when this thread's file tools are forwarded to a connected
    /// desktop client: registers a FRESH, independently-scoped copy of the client edit toolset onto a child
    /// thread (a spawned Coder). Sub-agents must NOT share the parent's guardrail state — a Coder starts with
    /// an empty context, so inheriting the parent's "already read" ledger blocks the very reads it needs and
    /// forces it to edit blind. Null when the project is local (ServerFileSystem is bound instead).</summary>
    public Func<Thread, bool>? ClientToolCloner;

    /// <summary>True while a connected desktop client's forwarded file tools are attached to this thread, meaning
    /// the project lives on the client's machine. Set and cleared with ClientToolCloner by the client WebSocket
    /// layer. Don't infer this from the tool list: a project on this server's disk has read_file too.</summary>
    internal bool HasClientTools => ClientToolCloner is not null;

    /// <summary>Absolute paths of files write_file created in this thread. write_file won't replace an existing
    /// file, except one ARI created here herself: rewriting her own draft can't wipe anyone else's code.</summary>
    internal readonly HashSet<string> CreatedFiles = new(StringComparer.OrdinalIgnoreCase);

    public readonly List<ThreadItem> History = new();

    /// <summary>The flattened display blocks for this thread — every visible <see cref="Response"/>'s blocks in
    /// order (each Response resolves its own <see cref="Subthread"/> anchors, so nesting recurses naturally).
    /// This is the DISPLAY projection a parent splices in at a <see cref="Subthread"/> anchor; it carries no
    /// thread header or timestamp, so a child renders seamlessly inside its parent's single response.</summary>
    internal List<ContentBlock> DisplayBlocks()
    {
        List<ContentBlock> blocks = new();
        foreach (ThreadItem item in History.ToArray())
            if (item is Response { IsVisible: true } r)
                blocks.AddRange(r.Blocks);
        return blocks;
    }

    /// <summary>Declared access of each registered tool, so a read-only agent can be limited to tools that only read.</summary>
    internal readonly Dictionary<string, ToolAccess> toolAccess = new();
    /// <summary>Per tool: what to tell the model when one result is too big for the context (see Tool.TooLarge).</summary>
    internal readonly Dictionary<string, Func<string, ToolSize, string>> toolTooLarge = new();

    /// <summary>True for a thread no user is attached to (a pipeline's background step): nobody could approve a tool that
    /// changes things, so only tools that read are offered.</summary>
    internal bool ReadOnlyTools { get; set; }

    /// <summary>True while Engram's thread is doing a one-fact reflex save, so it ends after the first write.</summary>
    internal bool EngramReflex { get; set; }

    /// <summary>Notes this thread has opened with recall_memory. Engram may only delete what it has read.</summary>
    internal HashSet<string> BrainReads { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal readonly Dictionary<string, (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun)> tools = new();

    /// ##########################
    ///     Lifecycle
    /// ##########################
    public ThreadState State = ThreadState.Active;
    internal readonly List<TimeSpan> responseSamples = new();
    internal DateTime ariRepliedAt = DateTime.MinValue;
    internal Timer? inactivityTimer;
    internal Timer? dormantTimer;

    public DateTime LastMessageAt { get; internal set; } = DateTime.MinValue;

    /// <summary>Proof that Engram has processed the conversation in its current state. Set true when a
    /// sweep completes (or there is nothing to save); reset to false whenever new user input arrives.
    /// A thread may only advance from Dormant to Deleted while this is true.</summary>
    public bool EngramProcessed { get; internal set; }

    /// <summary>When the delete-gate first started waiting on Engram for the current cycle. Null once
    /// EngramProcessed is true or a new user message resets the cycle. Backs the hard cap in
    /// <see cref="Delete"/> so a stuck Engram sweep can never strand a thread (and its scratchpad) forever.</summary>
    private DateTime? engramGateStartedAt;

    /// <summary>False for Guest-role threads — blocks Engram sweeps and Brain memory recall so guest
    /// conversations never touch the Master's personal memory. Defaults to true for all other sources
    /// (Discord, proactive, internal) so existing behaviour is preserved.</summary>
    public bool HasMemoryAccess { get; set; } = true;

    /// <summary>True when she's talking to someone other than the Master: a guest's chat, a server channel, or a DM she
    /// opened with someone else. Such conversations get filtered recall and none of the Master's own tools.</summary>
    internal bool IsGuarded =>
        !HasMemoryAccess
        || IsSharedChannel
        || (Medium == ThreadMedium.Channel && PlatformContext is not null);

    /// <summary>True only for a chat the admin is having in the app (web/desktop), set on each message by the
    /// chat API. Gates tools that act with the admin's own accounts (the github tool) — off by default, so
    /// Discord, guest, proactive and internal threads never get them.</summary>
    public bool IsAdminChat { get; set; }

    /// <summary>The user ID (from the JWT NameIdentifier claim) that created this thread.
    /// Null for system-created threads (proactive, Discord, internal).</summary>
    public string? OwnerId { get; set; }

    /// <summary>True once the user has said anything in this thread — the gate for whether a dormant
    /// sweep has anything to learn. An unanswered proactive thread has none.</summary>
    internal bool HasUserMessages => History.OfType<Prompt>().Any();

    /// <summary>The active→inactive countdown: the average of this thread's response times plus a fixed
    /// safety buffer, floored at (and defaulting, with no samples yet, to) the floor.</summary>
    internal TimeSpan ResponseWindow
    {
        get
        {
            TimeSpan floor = TimeSpan.FromMinutes(RESPONSE_WINDOW_FLOOR_MIN);
            if (responseSamples.Count == 0)
                return floor;
            double avgSec   = responseSamples.Average(s => s.TotalSeconds);
            TimeSpan window = TimeSpan.FromSeconds(avgSec) + TimeSpan.FromMinutes(RESPONSE_WINDOW_BUFFER_MIN);
            return window > floor ? window : floor;
        }
    }
    /// ##########################


    /// ##########################
    ///     Send-loop state
    /// ##########################
    // These are accessed by Agent.Prompt / Agent.Send during request processing.
    // preserveOnCancel is also set by Pipeline.cs on cancel.
    internal readonly SemaphoreSlim sendLock = new(1, 1);
    internal bool preserveOnCancel = false;

    internal volatile LiveCallInfo? liveCallInfo;
    public LiveCallInfo? LiveCall => liveCallInfo;

    internal Response? streamingResponse;
    internal string       streamedText = "";

    /// <summary>Mirror of the turn's reasoning-so-far, updated as thinking streams. Lets a preserved cancel
    /// (Esc = stop) keep the chain of thought on the partial response — the local ReasoningBuilder lives
    /// inside Send and isn't reachable from the cancel handler.</summary>
    internal string streamedReasoning = "";

    /// <summary>Messages the user jumped in with WHILE a turn is streaming ("stop and read this, then
    /// continue"). Drained by the agent loop — mid-think via the steering redirect, or at the top of the
    /// next step (between tool rounds) — and fed back into the model with the reasoning preserved, so Ari
    /// folds the new information into her existing chain of thought rather than starting over.</summary>
    internal readonly ConcurrentQueue<(string User, string Text, List<Attachment> Attachments, string? ClientId)> Interjections = new();

    /// <summary>Set by Agent.SplitResponse when a mid-turn interjection splits the turn: "{user}{text}".
    /// The streaming callback emits it to the client as a [SPLIT] control line before the continuation's
    /// content, so the client finalizes the current bubble, shows the interjection, and opens a new bubble
    /// live rather than only on the final history reload. Consumed (cleared) on the next delta.</summary>
    internal string? PendingSplitNotice;

    /// <summary>True while a turn is streaming and at least one interjection is waiting to be folded in.</summary>
    internal bool HasInterjections => !Interjections.IsEmpty;

    /// <summary>Queue a mid-turn user message for the agent loop to fold into the current response.</summary>
    internal void Interject(string user, string text, List<Attachment> attachments, string? clientId = null) => Interjections.Enqueue((user, text, attachments, clientId));

    /// <summary>Set by the agent loop only while a tool is executing: lets a long-running tool (e.g. spawn_coder)
    /// append rendered display content into the agent's in-progress response, so a sub-agent's work shows inline
    /// and persists. Null when no tool is running.</summary>
    internal Func<string, Task>? ToolDisplaySink;

    /// <summary>The accumulated text of the response currently being generated, or null when idle.</summary>
    public string? StreamingText => streamingResponse?.StreamText;

    internal void SetLiveCall(LiveCallInfo liveCall) => liveCallInfo = liveCall;
    internal void ClearLiveCall() => liveCallInfo = null;
    /// ##########################


    /// ##########################
    ///     Attachments
    /// ##########################
    private readonly List<Attachment> pendingMessageAtts = new();

    internal string? PlatformContext { get; set; }

    /// <summary>Where this conversation lives. A message from a chat service sets it to Channel.</summary>
    public ThreadMedium Medium { get; set; } = ThreadMedium.Web;

    /// <summary>When <see cref="Medium"/> is Channel: true for a server channel (text or voice) that anyone there can
    /// read, false for a direct message. Stamped when the thread is made (see <see cref="Channels.StampPlace"/>).</summary>
    public bool InSharedChannel { get; set; }

    /// <summary>A server channel on a chat service: anyone there could be talking to her.</summary>
    public bool IsSharedChannel => Medium == ThreadMedium.Channel && InSharedChannel;

    /// <summary>Context an API client gives this thread (the end user's name, role, which screen they're on): read by the
    /// model on every turn, never shown as a message. Set with POST /threads or PUT /threads/{key}/context.</summary>
    public string? ApiContext { get; set; }

    /// <summary>The chat service this conversation is on ("discord"), when <see cref="Medium"/> is Channel.</summary>
    public string? ChannelService { get; set; }

    /// <summary>Where the latest message came from on that service, so replies and files ARI presents go back there.</summary>
    public string? ChannelTarget { get; set; }

    /// <summary>The thread this one reports to (see <see cref="ParentReports"/>), for a conversation another thread
    /// opened, like a DM from discord_dm_user. Null for a top-level thread.</summary>
    internal string? ReportsTo { get; set; }

    /// <summary>Why the parent opened this conversation and what it needs back, shown to the agent in the system
    /// prompt so it can handle follow-up questions on its own.</summary>
    internal string? Brief { get; set; }

    /// <summary>Name of the project this thread is bound to (null when none). Engram files a code thread's
    /// decisions and status on the brain's <c>Projects/{ProjectName}</c> note. Set wherever a project is bound
    /// (<see cref="LLMModule.BindProjectContext"/>, the chat API's per-message bind).</summary>
    internal string? ProjectName { get; set; }

    /// <summary>Set by the <c>switch_pipeline</c> tool on a Dialogue thread: the dialogue turn finishes, then the
    /// router moves the thread onto the Code pipeline and runs the request there. Holds the tool's brief.</summary>
    internal string? PendingCoderHandoff { get; set; }

    /// <summary>The persona this conversation speaks in (see <see cref="PersonaStore"/>). Null = the default one.</summary>
    public string? PersonaId { get; set; }

    /// <summary>The lane this conversation uses in each slot pool (pool name → slot id), chosen the first time it needs one
    /// and kept, so its prompt cache stays on one llama-server slot. See <see cref="NamedSlot.Pool"/>.</summary>
    internal ConcurrentDictionary<string, Guid> PoolLanes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Key => threadKey;

    internal event Action? Updated;
    internal event Action? BufferFull;
    internal event Action<string, string>? ExchangeCompleted;
    internal event Action? BecameInactive;
    /// <summary>Fires on entry to Dormant — the Engram trigger point.</summary>
    internal event Action? BecameDormant;
    internal event Action? Deleted;
    internal event Action<string>? Streaming;
    internal event Action? StreamingFinished;
    /// <summary>Fires when a file is ready in the thread's scratchpad (e.g. a generated image). Payload is
    /// the API-relative URL path the client can fetch immediately.</summary>
    internal event Action<string>? ScratchpadFileReady;

    internal void RaiseUpdated() => Updated?.Invoke();
    internal void RaiseExchangeCompleted(string p, string r) => ExchangeCompleted?.Invoke(p, r);
    internal void RaiseBufferFull() => BufferFull?.Invoke();
    internal void RaiseStreaming(string text) => Streaming?.Invoke(text);
    internal void RaiseStreamingFinished() => StreamingFinished?.Invoke();
    internal void RaiseScratchpadFileReady(string url) => ScratchpadFileReady?.Invoke(url);
    /// ##########################


    /// ##########################
    ///     Constructor
    /// ##########################
    internal Thread(ThreadPipeline pipeline, string threadKey, string? platformContext = null)
    {
        Pipeline        = pipeline;
        this.threadKey  = threadKey;
        PlatformContext = platformContext;
    }
    /// ##########################


    /// ##########################
    ///     Tools
    /// ##########################
    public void RegisterTool(string name, object schema, Func<string, Task<ToolResult>> executor, Func<string, string>? displayFormatter = null, Func<string, string>? displayAfterFormatter = null, Func<string, string?>? streamingDisplayFormatter = null, Func<string, string?>? streamingPreCheck = null, Func<string, string?>? preCheck = null, Func<string, ToolResult, ToolResult>? postRun = null)
        => tools[name] = (schema, executor, displayFormatter, displayAfterFormatter, streamingDisplayFormatter, streamingPreCheck, preCheck, postRun);

    public void UnregisterTool(string name)
        => tools.Remove(name);
    /// ##########################


    /// ##########################
    ///     History
    /// ##########################
    /// <summary>When the history exceeds maxChars, whole turns are evicted from the front until
    /// it fits within this fraction of the budget. Evicting past the trigger point (hysteresis)
    /// keeps the window start — and therefore the llama-server prompt prefix — stable for many
    /// turns instead of shifting on every message, which would force a full re-prefill each call.</summary>
    private const double EVICT_TO_FRACTION = 0.7;

    /// <summary>Index into History of the first item still inside the context window.
    /// Only ever moves forward, and only in whole-turn steps when a caller's char budget
    /// overflows. History is append-only apart from tail removals, so the index stays valid.</summary>
    private int contextStartIndex;

    /// <summary>The context window's start, exposed so a saved thread can be restored with the same window (see PersistedThreads).</summary>
    internal int ContextStart { get => contextStartIndex; set => contextStartIndex = value; }

    /// <summary>The context start when Dialogue last got a full memory block, or -1. While the window hasn't moved
    /// since, every block sent after it is still in view, so Recall only has to add what's new.</summary>
    internal int MemoryBlockStart = -1;

    /// <summary>Set by the pipeline for one turn: Recall was asked only for what's new since its last block.</summary>
    internal bool MemoryDeltaThisTurn;

    /// <summary>Per-thread context (platform, brief, privacy policy, live capabilities) sent as the conversation's
    /// opening message, after the shared system prompt. Rebuilt every turn by the agent.</summary>
    internal string? OpeningContext;

    internal List<ThreadMessage> GetChatHistory(int maxMessages = 0, int maxChars = 0)
    {
        if (contextStartIndex > History.Count)
            contextStartIndex = 0;

        List<(ThreadMessage Msg, int HistoryIndex, int Chars, bool EndsTurn)> kept = new();
        int charCount = 0;
        // An interjection splits one turn into two Responses that share a single trace — replay its calls once.
        HashSet<List<TraceStep>> replayedTraces = new(ReferenceEqualityComparer.Instance);

        for (int i = contextStartIndex; i < History.Count; i++)
        {
            ThreadItem item = History[i];
            string? content = item.ContextText;
            if (string.IsNullOrEmpty(content))
                continue;

            string author  = item.AuthorName ?? string.Empty;
            int    itemLen = author.Length + 2 + content.Length;

            // Past tool calls stay in context for conversations people are having, so whether ARI checked
            // something is visible rather than inferred. Internal/background threads keep prose only —
            // they run to a tight context budget.
            IReadOnlyList<IReadOnlyList<HistoryToolCall>>? toolBatches = null;
            if ((!Internal || KeepToolHistory) && item is Response { Trace: { } trace } && replayedTraces.Add(trace))
            {
                List<IReadOnlyList<HistoryToolCall>> batches = ToolHistory.Batches(trace, keepResults: KeepToolResults);
                if (batches.Count > 0)
                {
                    toolBatches = batches;
                    itemLen += batches.Sum(b => b.Sum(c => c.Name.Length + c.Args.Length + c.Result.Length));
                }
            }

            charCount += itemLen;
            kept.Add((new ThreadMessage(
                Role:        author == "ARI" ? "assistant" : "user",
                Username:    author,
                Content:     content,
                ToolBatches: toolBatches,
                Source:      item as Prompt), i, itemLen,
                // A turn is complete when an ariResponse closes. A Response only contributes
                // ContextText once it is Complete, so any Response seen here is a closed one.
                EndsTurn: item is Response));
        }

        if (maxChars > 0 && charCount > maxChars)
        {
            int target    = (int)(maxChars * EVICT_TO_FRACTION);
            int firstKept = 0;

            while (charCount > target)
            {
                // Advance to the item just past the next closed ariResponse — one whole turn.
                int next = firstKept;
                while (next < kept.Count && !kept[next].EndsTurn) next++;
                next++;
                // never evict the final (possibly still-open) turn
                if (next >= kept.Count)
                    break;

                for (int j = firstKept; j < next; j++) charCount -= kept[j].Chars;
                firstKept = next;
            }

            if (firstKept > 0)
            {
                contextStartIndex = kept[firstKept].HistoryIndex;
                kept.RemoveRange(0, firstKept);
            }
        }

        // Message-count trim with the SAME whole-turn hysteresis as the char eviction above. A plain
        // "remove down to exactly maxMessages" slides the window start one message every turn once the
        // limit is reached, which shifts the prompt prefix every turn and forces a full re-prefill each
        // time (measured: reuse collapsed 95%→5% and prefill spiked 2.5s→34s the turn a conversation
        // crossed 25 messages). Instead: only trigger past maxMessages, then evict whole turns down to
        // EVICT_TO_FRACTION of the limit and advance contextStartIndex, so the window start stays put
        // for several turns (re-prefill once every ~4 turns, not every turn).
        if (maxMessages > 0 && kept.Count > maxMessages)
        {
            int target    = Math.Max(1, (int)(maxMessages * EVICT_TO_FRACTION));
            int firstKept = 0;

            while (kept.Count - firstKept > target)
            {
                int next = firstKept;
                while (next < kept.Count && !kept[next].EndsTurn) next++;
                next++;
                // never evict the final (possibly still-open) turn
                if (next >= kept.Count)
                    break;

                firstKept = next;
            }

            if (firstKept > 0)
            {
                contextStartIndex = kept[firstKept].HistoryIndex;
                kept.RemoveRange(0, firstKept);
            }
        }

        List<ThreadMessage> result = new(kept.Count);
        foreach ((ThreadMessage msg, _, _, _) in kept) result.Add(msg);
        return result;
    }
    /// ##########################


    /// ##########################
    ///     Lifecycle
    /// ##########################
    // State machine: active ─window─▶ inactive ─1h─▶ dormant ─1h(+Engram)─▶ deleted; unread ─3h─▶ dormant.
    // Timers are single-shot; each transition disposes the previous and arms the next. inactivityTimer
    // carries the active→inactive (and unread→dormant) countdown; dormantTimer carries inactive→dormant,
    // dormant→delete, and the delete-retry poll.

    /// <summary>This object is being replaced by a converted copy under the same key (a pipeline switch): stop its
    /// timers so it can't fade to inactive or dormant, and run Engram or a deletion, for a conversation it no longer holds.</summary>
    internal void Retire() => DisposeTimers();

    private void DisposeTimers()
    {
        inactivityTimer?.Dispose(); inactivityTimer = null;
        dormantTimer?.Dispose();    dormantTimer    = null;
    }

    /// <summary>A real user message is being processed: cancel any pending deletion, enter Streaming (Ari
    /// is about to generate), and mark the conversation as needing (re)processing. No window is armed —
    /// the response is in flight and <see cref="OnResponseComplete"/> arms it when generation ends.</summary>
    internal void OnUserSend()
    {
        if (State == ThreadState.Deleted)
            return;
        DisposeTimers();
        State               = ThreadState.Streaming;
        EngramProcessed     = false;
        engramGateStartedAt = null;
    }

    /// <summary>Generation ended abnormally (cancel/error) before <see cref="OnResponseComplete"/> ran.
    /// Return to active and arm the response window so the thread doesn't strand in Streaming.</summary>
    internal void OnGenerationAborted()
    {
        if (State != ThreadState.Streaming)
            return;
        State = ThreadState.Active;
        ArmResponseWindow();
    }

    /// <summary>The user is composing (typing indicator): keep the thread alive and re-arm the response
    /// window so it does not drift to inactive/deletion mid-compose. A turn already in flight
    /// (<see cref="ThreadState.Streaming"/>) is left untouched — Streaming carries no timeout, and demoting
    /// it to Active here would arm the response window mid-turn, letting the thread fade to inactive/dormant
    /// (and run Engram) while Ari is still generating.</summary>
    internal void OnUserTyping()
    {
        if (State is ThreadState.Deleted or ThreadState.Streaming)
            return;
        DisposeTimers();
        State = ThreadState.Active;
        ArmResponseWindow();
    }

    /// <summary>Ari has finished a response — start the response-window countdown toward inactive.</summary>
    internal void OnResponseComplete()
    {
        if (State == ThreadState.Deleted)
            return;
        ariRepliedAt = DateTime.UtcNow;
        State        = ThreadState.Active;
        ArmResponseWindow();
    }

    /// <summary>Proactive opener sent: await the user's first reply for the unread grace period, then go
    /// dormant (Engram is skipped there since there are no user messages).</summary>
    internal void StartUnread()
    {
        if (State == ThreadState.Deleted)
            return;
        DisposeTimers();
        State = ThreadState.Unread;
        Shared.Logger.LogInformation("[Thread] ({ThreadKey}) unread — awaiting reply for {Hours}h.", threadKey, UNREAD_GRACE_HOURS);
        inactivityTimer = new Timer(_ => ToDormant(), null, TimeSpan.FromHours(UNREAD_GRACE_HOURS), Timeout.InfiniteTimeSpan);
    }

    private void ArmResponseWindow()
    {
        inactivityTimer?.Dispose();
        inactivityTimer = new Timer(_ => ToInactive(), null, ResponseWindow, Timeout.InfiniteTimeSpan);
    }

    private void ToInactive()
    {
        if (State != ThreadState.Active)
            return;
        State = ThreadState.Inactive;
        Shared.Logger.LogInformation("[Thread] ({ThreadKey}) inactive — dormant in {Min}m.", threadKey, INACTIVE_TO_DORMANT_MIN);
        BecameInactive?.Invoke();
        dormantTimer?.Dispose();
        dormantTimer = new Timer(_ => ToDormant(), null, TimeSpan.FromMinutes(INACTIVE_TO_DORMANT_MIN), Timeout.InfiniteTimeSpan);
    }

    private void ToDormant()
    {
        if (State is not (ThreadState.Inactive or ThreadState.Unread))
            return;
        State = ThreadState.Dormant;
        Shared.Logger.LogInformation("[Thread] ({ThreadKey}) dormant; deletion in {Min}m.", threadKey, DORMANT_TO_DELETE_MIN);
        BecameDormant?.Invoke();   // Engram runs here; handler marks EngramProcessed when there's nothing to save
        dormantTimer?.Dispose();
        dormantTimer = new Timer(_ => Delete(), null, TimeSpan.FromMinutes(DORMANT_TO_DELETE_MIN), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Delete the thread — but NEVER before Engram has processed it. This is the single, universal
    /// delete gate: whoever calls it (the dormant timer, a manual close, any direct caller), if the thread
    /// still has unprocessed user content it is moved to Dormant, Engram is (re)triggered, and actual
    /// removal is deferred — this method re-arms itself until <see cref="EngramProcessed"/> is set. Fires
    /// <see cref="Deleted"/> (registry removal + client broadcast) only once the sweep has completed.</summary>
    internal void Delete()
    {
        edits?.Delete();
        if (State == ThreadState.Deleted)
            return;

        if (!EngramProcessed && HasUserMessages && !Internal)
        {
            engramGateStartedAt ??= DateTime.UtcNow;
            TimeSpan gated = DateTime.UtcNow - engramGateStartedAt.Value;
            if (gated < TimeSpan.FromMinutes(DELETE_GATE_MAX_MIN))
            {
                if (State != ThreadState.Dormant)
                    State = ThreadState.Dormant;
                Shared.Logger.LogInformation("[Thread] ({ThreadKey}) delete gated — running Engram first; retrying in {Sec}s.", threadKey, DELETE_RETRY_SEC);
                BecameDormant?.Invoke();   // (re)trigger the sweep; handler no-ops if one is already running
                dormantTimer?.Dispose();
                dormantTimer = new Timer(_ => Delete(), null, TimeSpan.FromSeconds(DELETE_RETRY_SEC), Timeout.InfiniteTimeSpan);
                return;
            }
            // Engram has had DELETE_GATE_MAX_MIN to finish and never has — a stuck sweep must never strand
            // a thread (and its scratchpad) forever. Delete anyway; whatever Engram would have saved is lost,
            // but that is preferable to leaking scratchpad disk space indefinitely.
            Shared.Logger.LogWarning("[Thread] ({ThreadKey}) Engram never completed after {Min}m — deleting anyway.", threadKey, DELETE_GATE_MAX_MIN);
        }

        State = ThreadState.Deleted;
        DisposeTimers();

        // If FilesystemRoot is a scratchpad dir (not a registered project), delete it — unless this conversation is being
        // kept (Persistent Threads), in which case the scratchpad goes with it when the saved thread is deleted.
        if (!PersistedThreads.ShouldSave(this) && FilesystemRoot is { } root && root.StartsWith(Paths.ServerDir("Scratchpad"), StringComparison.OrdinalIgnoreCase))
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (Exception ex) { Shared.Logger.LogWarning("[Thread] ({ThreadKey}) scratchpad delete failed: {Err}", threadKey, ex.Message); }
        }

        Shared.Logger.LogInformation("[Thread] ({ThreadKey}) deleted.", threadKey);
        Deleted?.Invoke();
    }

    internal void AddItem(ThreadItem item)
    {
        History.Add(item);
        LastMessageAt = DateTime.UtcNow;
        Updated?.Invoke();
    }

    /// <summary>Removes a just-added command input when the command turned out to be unrecognised.</summary>
    internal void DropLastCommandInput()
    {
        if (History.Count > 0 && History[^1] is CommandInput)
        {
            History.RemoveAt(History.Count - 1);
            Updated?.Invoke();
        }
    }

    internal void Seed(IReadOnlyList<ThreadMessage> messages)
    {
        foreach (ThreadMessage m in messages)
        {
            if (m.Role == "assistant")
                History.Add(new Response { Content = ContentBlock.Parse(m.Content), Timestamp = DateTime.MinValue, State = LLM.State.Complete });
            else
                History.Add(new Prompt { AuthorName = m.Username, Text = m.Content, Timestamp = DateTime.MinValue });
        }
    }
    /// ##########################


    /// ##########################
    ///     Attachments
    /// ##########################
    public void AddMessageAttachment(Attachment attachment)
    {
        lock (pendingMessageAtts) { pendingMessageAtts.RemoveAll(a => a.Name == attachment.Name); pendingMessageAtts.Add(attachment); }
    }

    public bool RemoveMessageAttachment(string name)
    {
        lock (pendingMessageAtts) { return pendingMessageAtts.RemoveAll(a => a.Name == name) > 0; }
    }

    public IReadOnlyList<Attachment> GetMessageAttachments()
    {
        lock (pendingMessageAtts) { return pendingMessageAtts.ToList().AsReadOnly(); }
    }

    internal void ClearMessageAttachments()
    {
        lock (pendingMessageAtts) { pendingMessageAtts.Clear(); }
    }

    internal List<Attachment> SnapshotMessageAttachments(bool fromHistory)
    {
        if (fromHistory)
        {
            Prompt? lastMsg = History.OfType<Prompt>().LastOrDefault();
            return lastMsg?.Attachments?.ToList() ?? new();
        }
        lock (pendingMessageAtts) { return pendingMessageAtts.ToList(); }
    }
    /// ##########################
}
