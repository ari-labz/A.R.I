using System.Collections.Concurrent;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

// A thread may only be deleted from Dormant, after Engram has processed it (see Thread-Lifecycle-StateMachine).
public enum ThreadState { Unread, Active, Streaming, Inactive, Dormant, Deleted }

public enum ThreadPipeline { Dialogue, Code, Speech, Dream }

// Decides how things reach the user.
public enum ThreadMedium { Web, Desktop, Channel }

// Planning never edits; Development executes the approved plan.
public enum CodePhase { Planning, Development }

public class Thread
{
    // Named constants for now; promote to config if they need tuning.
    // Active to inactive floor, and the default with no data (minutes).
    private const int RESPONSE_WINDOW_FLOOR_MIN  = 5;
    // Safety buffer added to the average response time.
    private const int RESPONSE_WINDOW_BUFFER_MIN = 5;
    // A proactive opener waits this long for a first reply.
    private const int UNREAD_GRACE_HOURS         = 3;
    private const int INACTIVE_TO_DORMANT_MIN    = 5;
    private const int DORMANT_TO_DELETE_MIN      = 60;
    // Re-check cadence when Engram hasn't finished at delete time.
    private const int DELETE_RETRY_SEC           = 30;
    // Past this, delete and free the scratchpad anyway.
    private const int DELETE_GATE_MAX_MIN        = 120;

    private readonly string threadKey;

    public ThreadPipeline Pipeline { get; }

    // Null is Default.
    public string? GraphId { get; set; }
    public bool Internal { get; init; }

    public Thread? Parent { get; init; }

    public bool IsSubThread => Parent is not null;

    // Shown in the parent's live child list.
    public string? Label { get; init; }

    public string? Title { get; set; }

    // When set, auto-renaming stops.
    public string? CustomTitle { get; set; }

    public string? Code { get; init; }

    // Only that agent may use it.
    public string? OwnerAgent { get; init; }

    // Background threads keep prose only.
    internal bool KeepToolHistory { get; init; }

    // A step's own sub-thread needs the full results.
    internal bool KeepToolResults { get; init; }

    // A new message waits for a cancelled run to finish unwinding.
    internal readonly SemaphoreSlim RunLock = new(1, 1);

    internal int LastChatCount;

    // So Recall is asked only once.
    internal Response? WriteUpAsked;

    internal bool HasInView(string text)
    {
        if (text.Trim().Length == 0)
            return false;
        if (OpeningContext?.Contains(text, StringComparison.Ordinal) == true)
            return true;
        for (int i = Math.Min(contextStartIndex, History.Count); i < History.Count; i++)
        {
            if (History[i] is not Response { Trace: { } trace } response)
                continue;
            if (!KeepToolResults && response != streamingResponse)
                continue;
            foreach (TraceStep step in trace.ToList())
                if (step.Kind == TraceKind.ToolResult && step.Text?.Contains(text, StringComparison.Ordinal) == true)
                    return true;
        }
        return false;
    }

    private readonly List<Thread> children = new();

    // Throws if the code already belongs to a different agent.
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

    public Thread? FindChild(string code) { lock (children) { return children.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase)); } }


    public IReadOnlyList<Thread> Children
    {
        get { lock (children) { return children.ToList().AsReadOnly(); } }
    }

    internal void AddChild(Thread child)
    {
        lock (children) { children.Add(child); }
        Updated?.Invoke();
    }

    public readonly HashSet<string> PreReadPaths = new(StringComparer.OrdinalIgnoreCase);

    public bool AwaitingPlanApproval;

    private CodePhase phase = CodePhase.Planning;
    public CodePhase Phase
    {
        get => phase;
        set
        {
            phase = value;
            // Approval belongs to one build: going back to planning, by any route, ends it.
            if (value == CodePhase.Planning)
                PlanApproved = false;
        }
    }

    // Set only by the owner approving a plan. Phase can't stand in for it, because the model can start a build itself.
    public bool PlanApproved;

    // Self-contained so the Coder needs nothing else.
    public string? HandoffPayload;

    public bool PlanProposed;

    public bool RevisingPlan;

    // Orthogonal to Phase: it blocks edits in any phase.
    public bool SafeMode;

    // A clean phase boundary.
    public bool EndTurnNow;

    // Set once this reply has used up its searches, so the browser stops searching too.
    internal bool SearchesSpent;

    public readonly HashSet<string> TouchedFiles = new(StringComparer.OrdinalIgnoreCase);

    internal string? FilesystemRoot { get; set; }
    // A chat that isn't a Code thread had none, so its edits were never guarded.
    private FileSnapshots? snapshots;
    internal FileSnapshots? Snapshots { get => snapshots ??= new FileSnapshots { History = Internal ? null : Edits }; set => snapshots = value; }
    private EditHistory? edits;
    internal EditHistory Edits => edits ??= new EditHistory(Path.Combine(Paths.ServerDir("EditHistory"), threadKey));
    internal bool IsBrainVault { get; set; }
    internal bool IsRemoteProject { get; set; }
    // From then on its commands belong on that machine.
    internal bool DesktopBound { get; set; }
    internal bool DesktopConnected { get; set; }
    public DesktopLink? Desktop { get; set; }
    // She went to sleep during this turn, so its reply isn't news for anyone's phone.
    internal bool AsleepAgain { get; set; }
    internal CancellationToken Ct { get; set; }

    public int TurnSerial;

    public Func<Thread, bool>? ClientToolCloner;

    internal bool HasClientTools => ClientToolCloner is not null;

    // write_file won't replace an existing file, except one it created.
    internal readonly HashSet<string> CreatedFiles = new(StringComparer.OrdinalIgnoreCase);

    public readonly List<ThreadItem> History = new();

    internal List<ContentBlock> DisplayBlocks()
    {
        List<ContentBlock> blocks = new();
        foreach (ThreadItem item in History.ToArray())
            if (item is Response { IsVisible: true } r)
                blocks.AddRange(r.Blocks);
        return blocks;
    }

    internal readonly Dictionary<string, ToolAccess> toolAccess = new();
    internal readonly Dictionary<string, Func<string, ToolSize, string>> toolTooLarge = new();

    // Nobody could approve a tool there.
    internal bool ReadOnlyTools { get; set; }

    // So it ends after the first write.
    internal bool EngramReflex { get; set; }

    // Engram may only delete what it has read.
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

    public bool EngramProcessed { get; internal set; }

    private DateTime? engramGateStartedAt;

    // Guest conversations never reach the brain.
    public bool HasMemoryAccess { get; set; } = true;

    internal bool IsGuarded =>
        !HasMemoryAccess
        || IsSharedChannel
        || (Medium == ThreadMedium.Channel && PlatformContext is not null);

    public bool IsAdminChat { get; set; }

    // Null for system-created threads.
    public string? OwnerId { get; set; }

    // Nothing said means a dormant sweep has nothing to save.
    internal bool HasUserMessages => History.OfType<Prompt>().Any();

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
    internal readonly SemaphoreSlim sendLock = new(1, 1);
    internal bool preserveOnCancel = false;
    // How much of a spoken reply they heard before talking over it.
    internal string? CutReplyTo;

    internal volatile LiveCallInfo? liveCallInfo;
    public LiveCallInfo? LiveCall => liveCallInfo;

    internal Response? streamingResponse;
    internal string       streamedText = "";

    // Lets a preserved cancel keep the thinking so far.
    internal string streamedReasoning = "";

    // Drained between tool rounds.
    internal readonly ConcurrentQueue<(string User, string Text, List<Attachment> Attachments, string? ClientId)> Interjections = new();

    internal string? PendingSplitNotice;

    internal bool HasInterjections => !Interjections.IsEmpty;

    internal void Interject(string user, string text, List<Attachment> attachments, string? clientId = null)
    {
        Interjections.Enqueue((user, text, attachments, clientId));
        InterjectionQueued?.Invoke();
    }

    // A step still reading the conversation (no output yet) restarts on this, so a new message isn't held for minutes.
    internal event Action? InterjectionQueued;

    // Lets a long-running tool fold in progress.
    internal Func<string, Task>? ToolDisplaySink;

    public string? StreamingText => streamingResponse?.StreamText;

    internal void SetLiveCall(LiveCallInfo liveCall) => liveCallInfo = liveCall;
    internal void ClearLiveCall() => liveCallInfo = null;
    /// ##########################


    /// ##########################
    ///     Attachments
    /// ##########################
    private readonly List<Attachment> pendingMessageAtts = new();

    internal string? PlatformContext { get; set; }

    public ThreadMedium Medium { get; set; } = ThreadMedium.Web;

    public bool InSharedChannel { get; set; }

    // Anyone there could be talking to her.
    public bool IsSharedChannel => Medium == ThreadMedium.Channel && InSharedChannel;

    public string? ApiContext { get; set; }

    public string? ChannelService { get; set; }

    // So replies and files go back there.
    public string? ChannelTarget { get; set; }

    internal string? ReportsTo { get; set; }

    internal string? Brief { get; set; }

    internal string? ProjectName { get; set; }

    // Opens the project's knowledge base.
    public string? ProjectId { get; set; }

    // The dialogue turn finishes, then the router moves the thread.
    internal string? PendingCoderHandoff { get; set; }

    // Null is the default persona.
    public string? PersonaId { get; set; }

    // Chosen the first time it's needed and kept, so the slot's cache stays warm.
    internal ConcurrentDictionary<string, Guid> PoolLanes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Key => threadKey;

    internal event Action? Updated;
    internal event Action? BufferFull;
    internal event Action<string, string>? ExchangeCompleted;
    internal event Action? BecameInactive;
    // The Engram trigger point.
    internal event Action? BecameDormant;
    internal event Action? Deleted;
    internal event Action<string>? Streaming;
    internal event Action? StreamingFinished;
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
    // Whole turns are evicted so the cut never lands mid-turn.
    private const double EVICT_TO_FRACTION = 0.7;

    // Only ever moves forward, so the cached prefix stays valid.
    private int contextStartIndex;

    internal int ContextStart { get => contextStartIndex; set => contextStartIndex = value; }

    internal int MemoryBlockStart = -1;

    internal bool MemoryDeltaThisTurn;

    internal string? OpeningContext;
    // Put in front of the agent before its first message; kept in the opening context from then on.
    internal string? OpenNotes;
    // Set on a Recall thread that answers with line numbers.
    internal NoteLines? Lines;
    // Recall still working when she started to answer; what it finds goes with the next message.
    internal Task<string?>? LateRecall;
    internal GraphPipeline.Ahead? AheadRecall;

    // Chat services already put "[dd/MM/yyyy HH:mm]" in front of each message (Channels.cs).
    private static readonly System.Text.RegularExpressions.Regex alreadyStamped = new(@"^\[\d{2}/\d{2}/\d{4} \d{2}:\d{2}\]");

    // A message's own words without the stamp in front, for searches that should match what was said, not when.
    internal static string WithoutStamp(string content)
    {
        System.Text.RegularExpressions.Match m = alreadyStamped.Match(content);
        return m.Success ? content[m.Length..].TrimStart() : content;
    }

    internal List<ThreadMessage> GetChatHistory(int maxMessages = 0, int maxChars = 0)
    {
        if (contextStartIndex > History.Count)
            contextStartIndex = 0;

        List<(ThreadMessage Msg, int HistoryIndex, int Chars, bool EndsTurn)> kept = new();
        int charCount = 0;
        // Its calls are replayed once.
        HashSet<List<TraceStep>> replayedTraces = new(ReferenceEqualityComparer.Instance);

        for (int i = contextStartIndex; i < History.Count; i++)
        {
            ThreadItem item = History[i];
            string? content = item.ContextText;
            if (string.IsNullOrEmpty(content))
                continue;

            string author  = item.AuthorName ?? string.Empty;
            // Each message from a person carries when it was sent, so Ari knows how long ago something was said and, from the
            // newest one, what time it is now. Her own replies don't: she would start copying the stamp into them. A stamp never
            // changes once sent, so the cached part of the conversation stays the same.
            if (item is Prompt && author != "ARI" && item.Timestamp != DateTime.MinValue && !alreadyStamped.IsMatch(content))
                content = $"[{item.Timestamp:dd/MM/yyyy HH:mm}] {content}";
            int    itemLen = author.Length + 2 + content.Length;

            // So whether ARI checked something is still visible.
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
                Role:        author == "ARI" ? MessageRole.Assistant : MessageRole.User,
                Username:    author,
                Content:     content,
                ToolBatches: toolBatches,
                Source:      item as Prompt), i, itemLen,
                EndsTurn: item is Response));
        }

        if (maxChars > 0 && charCount > maxChars)
        {
            int target    = (int)(maxChars * EVICT_TO_FRACTION);
            int firstKept = 0;

            while (charCount > target)
            {
                int next = firstKept;
                while (next < kept.Count && !kept[next].EndsTurn)
                    next++;
                next++;
                // Never evict the final, possibly open, turn.
                if (next >= kept.Count)
                    break;

                for (int j = firstKept; j < next; j++)
                    charCount -= kept[j].Chars;
                firstKept = next;
            }

            if (firstKept > 0)
            {
                contextStartIndex = kept[firstKept].HistoryIndex;
                kept.RemoveRange(0, firstKept);
            }
        }

        // The same whole-turn hysteresis as the char eviction, so the window doesn't shift every message.
        if (maxMessages > 0 && kept.Count > maxMessages)
        {
            int target    = Math.Max(1, (int)(maxMessages * EVICT_TO_FRACTION));
            int firstKept = 0;

            while (kept.Count - firstKept > target)
            {
                int next = firstKept;
                while (next < kept.Count && !kept[next].EndsTurn)
                    next++;
                next++;
                // Never evict the final, possibly open, turn.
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
        foreach ((ThreadMessage msg, _, _, _) in kept)
            result.Add(msg);
        return result;
    }
    /// ##########################


    /// ##########################
    ///     Lifecycle
    /// ##########################

    // A pipeline switch replaces this object, so its timers must stop.
    internal void Retire() => DisposeTimers();

    private void DisposeTimers()
    {
        inactivityTimer?.Dispose();
        inactivityTimer = null;
        dormantTimer?.Dispose();
        dormantTimer    = null;
    }

    internal void OnUserSend()
    {
        if (State == ThreadState.Deleted)
            return;
        DisposeTimers();
        State               = ThreadState.Streaming;
        EngramProcessed     = false;
        engramGateStartedAt = null;
    }

    internal void OnGenerationAborted()
    {
        if (State != ThreadState.Streaming)
            return;
        State = ThreadState.Active;
        ArmResponseWindow();
    }

    // So it doesn't go inactive while the user types.
    internal void OnUserTyping()
    {
        if (State is ThreadState.Deleted or ThreadState.Streaming)
            return;
        DisposeTimers();
        State = ThreadState.Active;
        ArmResponseWindow();
    }

    internal void OnResponseComplete()
    {
        if (State == ThreadState.Deleted)
            return;
        ariRepliedAt = DateTime.UtcNow;
        State        = ThreadState.Active;
        ArmResponseWindow();
    }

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
        // Engram runs here; the handler marks EngramProcessed when there's nothing to save.
        BecameDormant?.Invoke();
        dormantTimer?.Dispose();
        dormantTimer = new Timer(_ => Delete(), null, TimeSpan.FromMinutes(DORMANT_TO_DELETE_MIN), Timeout.InfiniteTimeSpan);
    }

    // For a throwaway copy of a chat: nothing is saved or remembered.
    internal void Discard()
    {
        State = ThreadState.Deleted;
        DisposeTimers();
    }

    // The single, universal delete gate: never before Engram has processed the thread.
    internal void Delete()
    {
        edits?.Delete();
        if (State == ThreadState.Deleted)
            return;

        // Held until Engram has read the whole thread: deleting first would lose memories for good. A sweep that hasn't finished by
        // DELETE_GATE_MAX_MIN is still waited for, just checked less often.
        if (!EngramProcessed && HasUserMessages && !Internal)
        {
            engramGateStartedAt ??= DateTime.UtcNow;
            bool overdue = DateTime.UtcNow - engramGateStartedAt.Value >= TimeSpan.FromMinutes(DELETE_GATE_MAX_MIN);
            if (State != ThreadState.Dormant)
                State = ThreadState.Dormant;
            if (overdue)
                Shared.Logger.LogWarning("[Thread] ({ThreadKey}) Engram still hasn't finished after {Min}m; holding the delete.", threadKey, DELETE_GATE_MAX_MIN);
            else
                Shared.Logger.LogInformation("[Thread] ({ThreadKey}) delete gated — running Engram first; retrying in {Sec}s.", threadKey, DELETE_RETRY_SEC);
            // Re-triggers the sweep; the handler no-ops if one is already running.
            BecameDormant?.Invoke();
            dormantTimer?.Dispose();
            dormantTimer = new Timer(_ => Delete(), null, overdue ? TimeSpan.FromMinutes(DELETE_GATE_MAX_MIN / 24) : TimeSpan.FromSeconds(DELETE_RETRY_SEC), Timeout.InfiniteTimeSpan);
            return;
        }

        State = ThreadState.Deleted;
        DisposeTimers();

        if (!PersistedThreads.ShouldSave(this) && FilesystemRoot is { } root && root.StartsWith(Paths.ServerDir("Scratchpad"), StringComparison.OrdinalIgnoreCase))
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (Exception ex) { Shared.Logger.LogWarning("[Thread] ({ThreadKey}) scratchpad delete failed: {Err}", threadKey, ex.Message); }
        }

        Shared.Logger.LogInformation("[Thread] ({ThreadKey}) deleted.", threadKey);
        Deleted?.Invoke();
        // Persistent Threads keeps a saved thread on purpose; its traces go when that copy is deleted.
        if (!PersistedThreads.ShouldSave(this) && !Internal)
            ThreadTraces.DeleteWhenSwept(threadKey);
    }

    internal void AddItem(ThreadItem item)
    {
        History.Add(item);
        LastMessageAt = DateTime.UtcNow;
        Updated?.Invoke();
    }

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
            if (m.Role == MessageRole.Assistant)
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
        lock (pendingMessageAtts)
        {
            pendingMessageAtts.RemoveAll(a => a.Name == attachment.Name);
            pendingMessageAtts.Add(attachment);
        }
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
