using ARI.Common;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ARI.BrainVault;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal partial class Engram : MemoryAgent, IDisposable
{
    /// ##########################
    ///     Constants
    /// ##########################
    private const int EXTRACT_MAX_TOKENS = 6000;
    private const double EXTRACT_TEMPERATURE = 0.3;
    // A day-log entry covers every topic of a long conversation; 300 tokens cut entries off mid-sentence.
    private const int LOG_SUMMARY_MAX_TOKENS = 800;
    private const int OVERSIZED_BLOCK_CHARS = 600;

    // Each Stage-3 call places one entity in its own thread, so there's no multi-entity confusion.

    [JsonIgnore] internal Dialogue?    dialogue       { get; set; }
    [JsonIgnore] internal Context?     context        { get; set; }
    [JsonIgnore] internal string       PersistentDir  { get; set; } = string.Empty;

    internal override bool WaitsForCalls => true;

    public int TurnsBeforeSweep { get; set; } = 10;

    private readonly Dictionary<string, DateTime> lastRun = new();
    private readonly Dictionary<string, int> lastHistoryCount = new();
    private readonly ConcurrentDictionary<string, int> exchangeCounts = new(StringComparer.OrdinalIgnoreCase);

    // Sweeps start after the messages Engram had already swept.
    internal void MarkHistoryRestored(string threadKey, int sweptCount) { lock (lastRun) lastHistoryCount[threadKey] = sweptCount; }

    // Saved with the thread so a restore doesn't re-sweep.
    internal int SweptCount(string threadKey) { lock (lastRun) return lastHistoryCount.TryGetValue(threadKey, out int c) ? c : 0; }

    internal static int ConversationCount(Thread thread) => ConversationCount(thread.History);
    internal static int ConversationCount(IEnumerable<ThreadItem> items) => items.Count(i => i is LLM.Prompt or Response);
    private readonly SemaphoreSlim engramLock = new(1, 1);
    private readonly SemaphoreSlim reflexLock = new(1, 1);
    private readonly ConcurrentDictionary<string, int> sweepingThreads = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> pendingQueue = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    // Reset when a sweep starts.
    internal bool ShouldIntervalSweep(string threadKey)
    {
        if (TurnsBeforeSweep <= 0)
            return false;
        int count = exchangeCounts.AddOrUpdate(threadKey, 1, (_, c) => c + 1);
        return count >= TurnsBeforeSweep;
    }

    private ConcurrentDictionary<string, Thread> threads = new();

    internal event Action<string>? SweepCompleted;

    internal bool IsSweeping(string threadKey) => sweepingThreads.ContainsKey(threadKey);

    internal bool IsSaving(string threadKey) => IsSweeping(threadKey) || reflexDraining.ContainsKey(threadKey);

    // How many messages the sweep's snapshot covers, so the chat can mark where it was taken; null while unknown or not sweeping.
    internal int? SweepingAt(string threadKey) => sweepingThreads.TryGetValue(threadKey, out int at) && at > 0 ? at : null;

    // At xhigh it wanders for thousands of tokens on a simple save.
    public Engram() { ReasoningEffortOverride = "medium"; }

    internal static Engram? Current { get; private set; }

    internal void Init(Dialogue dialogue, Context? context, ConcurrentDictionary<string, Thread> threads)
    {
        Current = this;
        this.dialogue = dialogue;
        this.context  = context;
        this.threads  = threads;

        dialogue.ThreadDeleted += threadKey =>
        {
            lastRun.Remove(threadKey);
            lastHistoryCount.Remove(threadKey);
            lock (pendingQueue)
                pendingQueue.Remove(threadKey);
        };
    }

    internal bool IsEnabled { get; private set; } = true;
    /// ##########################


    /// ##########################
    ///     Model server outage backoff
    /// ##########################
    // Each failure doubles the pause before the next sweep, so a down server isn't hammered.
    private static readonly TimeSpan backoffFirst = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan backoffMax = TimeSpan.FromMinutes(30);
    private int serverFailures;
    private DateTime serverRetryAt = DateTime.MinValue;
    private readonly object serverLock = new();

    private bool ServerDownUntil(out TimeSpan wait)
    {
        lock (serverLock)
        {
            wait = serverRetryAt - DateTime.UtcNow;
            return wait > TimeSpan.Zero;
        }
    }

    private void NoteServerAnswer(bool answered)
    {
        lock (serverLock)
        {
            if (answered)
            {
                if (serverFailures > 0)
                    Shared.Logger.LogInformation("[Engram] Model server answering again after {N} failed tries; sweeps resume.", serverFailures);
                serverFailures = 0;
                serverRetryAt = DateTime.MinValue;
                return;
            }
            serverFailures++;
            double secs = Math.Min(backoffMax.TotalSeconds, backoffFirst.TotalSeconds * Math.Pow(2, serverFailures - 1));
            serverRetryAt = DateTime.UtcNow.AddSeconds(secs);
            if (serverFailures == 1)
                Shared.Logger.LogWarning("[Engram] Model server isn't answering; sweeps pause and retry with a growing wait (up to {Max} min).", backoffMax.TotalMinutes);
        }
    }

    internal void Enable()
    {
        IsEnabled = true;
        Shared.Logger.LogInformation("[Engram] Enabled.");

        string[] queued;
        lock (pendingQueue)
        {
            queued = [.. pendingQueue];
            pendingQueue.Clear();
        }
        foreach (string key in queued)
            _ = Task.Run(async () =>
            {
                try { await RunEngram(key, "queued"); }
                catch (Exception ex) { Shared.Logger.LogWarning("[Engram] Queued sweep failed for {Key}: {Err}", key, ex.Message); }
            });
        if (queued.Length > 0)
            Shared.Logger.LogInformation("[Engram] Draining {Count} queued thread(s).", queued.Length);
    }

    internal void Disable()
    {
        IsEnabled = false;
        Shared.Logger.LogInformation("[Engram] Disabled.");
    }

    internal int PurgeNotes() => Brain.PurgeAllNotes();

    public void Dispose()
    {
        engramLock.Dispose();
        httpClient.Dispose();
    }

    // force (manual close) bypasses the disabled gate and waits.
    internal static bool MaySweep(Thread thread) =>
        !thread.Internal && thread.HasUserMessages && (UserSettings.EngramOthers.Enabled || (thread.HasMemoryAccess && thread.OwnerId is not null));

    // A reply may append to the live history while a parallel sweep reads.
    private static List<ThreadItem> SnapshotHistory(Thread t)
    {
        for (int i = 0; i < 5; i++)
            try { return new List<ThreadItem>(t.History); } catch (InvalidOperationException) { }
        return new List<ThreadItem>();
    }

    internal async Task<bool> RunEngram(string threadKey, string trigger, bool force = false, Thread? saved = null, int? from = null)
    {
        // In DevMode the brain it writes to is a throwaway copy.

        // Guild threads reach the brain only when remember other people is on.
        Thread? sweptThread = saved ?? threads.GetValueOrDefault(threadKey);
        (ThreadMedium medium, bool shared) = sweptThread is not null ? (sweptThread.Medium, sweptThread.InSharedChannel) : Channels.PlaceOf(threadKey);
        if (medium == ThreadMedium.Channel && shared && !UserSettings.EngramOthers.Enabled)
        {
            if (sweptThread is not null)
                sweptThread.EngramProcessed = true;
            Shared.Logger.LogInformation("[Engram] [{ThreadKey}] skipped — guild threads are never swept into the brain.", threadKey);
            return true;
        }

        // What someone else says in a DM ARI opened is theirs, not the owner's.
        if (!UserSettings.EngramOthers.Enabled && sweptThread is { Medium: ThreadMedium.Channel, InSharedChannel: false, OwnerId: null } dmThread)
        {
            dmThread.EngramProcessed = true;
            Shared.Logger.LogInformation("[Engram] [{ThreadKey}] skipped — DMs with people other than the master user are never swept into the brain.", threadKey);
            return true;
        }

        if (!IsEnabled && !force)
        {
            lock (pendingQueue)
                pendingQueue.Add(threadKey);
            return false;
        }
        if (force)
            await engramLock.WaitAsync();
        else if (!await engramLock.WaitAsync(0))
            return false;
        sweepingThreads[threadKey] = 0;
        exchangeCounts[threadKey] = 0;

        string  placementKey = "";
        string  transcriptSeen = "";
        string  outcome        = "incomplete (unexpected exit)";
        int     committed      = 0;
        int     blockedCount   = 0;
        bool    processed      = false;
        int     snapshotCount  = 0;

        try
        {
            Thread? dialogueThread = sweptThread;
            List<ThreadItem> allItems = dialogueThread is not null ? SnapshotHistory(dialogueThread) : new List<ThreadItem>();
            List<ThreadItem> conversationItems = allItems.Where(i => i is LLM.Prompt or Response).ToList();
            snapshotCount = conversationItems.Count;
            sweepingThreads[threadKey] = snapshotCount;
            Notify?.Invoke(threadKey);

            bool    code    = dialogueThread?.Pipeline == ThreadPipeline.Code;
            string? project = code ? ProjectNameFor(dialogueThread!) : null;

            int lastCount = from ?? (lastHistoryCount.TryGetValue(threadKey, out int c) ? c : 0);
            List<ThreadItem> recentItems = conversationItems.Skip(lastCount).ToList();

            Shared.Logger.LogInformation("[Engram] [{ThreadKey}] sweep triggered (trigger: {Trigger})", threadKey, trigger);

            // An ARI-only thread has nothing from the user to store.
            if (!conversationItems.OfType<Prompt>().Any())
            {
                outcome   = "skipped — no user messages (ARI-only thread)";
                processed = true;
                if (from is null)
                    MarkSwept(threadKey, conversationItems.Count);
                return processed;
            }

            transcriptSeen = BuildTranscript(recentItems, code);
            if (string.IsNullOrWhiteSpace(transcriptSeen))
            {
                outcome   = "skipped — no new messages";
                processed = true;
                return processed;
            }

            // A second sweep never re-reads the full transcript.
            string transcript = transcriptSeen.Length > 0 ? transcriptSeen : BuildTranscript(recentItems, code);
            // A queued snapshot is older than the live conversation, so it must not rebuild the live summary.
            if (context is not null && from is null)
                await context.RebuildFromTranscript(threadKey, transcript);
            string contextSummary = context?.GetContext(threadKey) ?? string.Empty;
            string speaker = conversationItems.OfType<Prompt>().Select(p => p.AuthorName)
                .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a))
                ?? ReadStoredUserName()
                ?? "the user";

            // Stage 2 extracts everything, known or not; Stage 3 decides what is new.
            if (ServerDownUntil(out TimeSpan wait))
            {
                outcome = $"waiting — the model server is down; next try in {wait.TotalSeconds:0}s";
                Shared.Logger.LogDebug("[Engram] [{ThreadKey}] sweep held: model server down, next try in {Wait:0}s.", threadKey, wait.TotalSeconds);
                return processed;
            }
            Shared.Logger.LogInformation("[Engram] [{ThreadKey}] extracting entities...", threadKey);
            List<ExtractedEntity>? extracted = await ExtractAsync(transcript, contextSummary, code, project);
            NoteServerAnswer(extracted is not null);

            // A server that couldn't answer is not nothing to remember.
            if (extracted is null)
            {
                outcome = "failed — the model server didn't answer; the messages stay unswept for the next try";
                Shared.Logger.LogDebug("[Engram] [{ThreadKey}] sweep failed — extraction got no answer; will try again.", threadKey);
                return processed;
            }
            List<ExtractedEntity> entities = extracted;

            // Engram can run well after the fact, so the conversation's own date is used, not today.
            DateTime logStart = recentItems.Count > 0 ? recentItems[0].Timestamp : DateTime.Now;
            DateTime logEnd   = recentItems.Count > 0 ? recentItems[^1].Timestamp : DateTime.Now;
            string   conversationDate = logStart.ToString("yyyy-MM-dd");

            (int commits, int blocked) = await SaveAllAsync(threadKey, entities, speaker, conversationDate, code, project, source: saved);

            if (dialogueThread?.ProjectId is { } knownProject)
                await LearnAboutProject(knownProject, dialogueThread.ProjectName ?? "the project", transcript);

            // Falls back to a linked entity list if the summary can't be made.
            if (entities.Count > 0)
            {
                string logLine = code
                    ? await GenerateCodeSummary(transcript, speaker, project)
                    : await GenerateConversationSummary(transcript, speaker);
                if (string.IsNullOrWhiteSpace(logLine))
                {
                    IEnumerable<string> linked = entities.Select(e => e.Entity).Distinct(StringComparer.OrdinalIgnoreCase)
                        .Where(e => !e.Equals(speaker, StringComparison.OrdinalIgnoreCase))
                        .Select(e => $"[[{e}]]");
                    logLine = "Discussed: " + string.Join(", ", linked) + ".";
                }
                if (code)
                    AppendToConversationLog(logStart, logLine, logStart, logEnd, "Coding session");
                else
                    AppendToConversationLog(logStart, logLine, logStart, logEnd);
            }
            if (!code && entities.Count > 0)
                CleanLinks();

            if (from is null)
            {
                MarkSwept(threadKey, conversationItems.Count);
                // So the next start doesn't sweep these messages again.
                PersistedThreads.SetEngramSwept(threadKey, conversationItems.Count);
            }
            committed    = commits;
            blockedCount = blocked;
            outcome      = entities.Count == 0
                ? "0 memory change(s) committed (nothing extracted)"
                : $"{commits} memory change(s) committed ({entities.Count} entit{(entities.Count == 1 ? "y" : "ies")} considered" +
                  (blocked > 0 ? $", {blocked} blocked by the write-scope guard" : "") + ")";
            processed = true;
            Shared.Logger.LogInformation("[Engram] [{ThreadKey}] sweep complete — {Commits}/{Total} change(s), {Blocked} blocked.", threadKey, commits, entities.Count, blocked);
        }
        finally
        {
            SessionRecorder.StandaloneNote("Engram", placementKey.Length > 0 ? placementKey : $"engram:{threadKey}", "sweep", new Dictionary<string, object?>
            {
                ["trigger"]             = trigger,
                ["swept_thread"]        = threadKey,
                ["classified_transcript"] = transcriptSeen,
                ["commits"]             = committed,
                ["blocked"]             = blockedCount,
                ["outcome"]             = outcome,
                ["processed"]           = processed,
            });

            // A completed sweep, or nothing to store, releases the thread for deletion.
            if (processed && sweptThread is not null && ConversationCount(SnapshotHistory(sweptThread)) <= snapshotCount)
                sweptThread.EngramProcessed = true;

            sweepingThreads.TryRemove(threadKey, out _);
            engramLock.Release();
            SweepCompleted?.Invoke(threadKey);
        }
        return processed;
    }
    /// ##########################


    /// ##########################
    ///     The memory queue
    /// ##########################
    // A sweep never runs while she's talking.

    private static string QueueDir => Paths.ServerDir(Shared.DevMode ? "MemoryQueue.devrun" : "MemoryQueue");

    private static string? NeverSwept(Thread thread)
    {
        if (UserSettings.EngramOthers.Enabled)
            return null;
        if (thread.IsSharedChannel)
            return "guild threads are never swept into the brain";
        if (thread is { Medium: ThreadMedium.Channel, InSharedChannel: false, OwnerId: null })
            return "DMs with people other than the master user are never swept into the brain";
        return null;
    }

    internal bool TakeSnapshot(Thread thread, string trigger)
    {
        string? never = NeverSwept(thread);
        if (never is not null)
            Shared.Logger.LogInformation("[Engram] [{ThreadKey}] skipped — {Why}.", thread.Key, never);
        if (never is not null || !MaySweep(thread))
        {
            thread.EngramProcessed = true;
            return false;
        }
        lock (lastRun)
        {
            List<ThreadItem> items = SnapshotHistory(thread);
            int messages = ConversationCount(items.Where(i => i is not Response { State: State.Streaming }));
            int from = lastHistoryCount.TryGetValue(thread.Key, out int c) ? c : 0;
            exchangeCounts[thread.Key] = 0;
            if (messages <= from)
            {
                if (ConversationCount(items) <= from)
                    thread.EngramProcessed = true;
                return false;
            }

            string safe = string.Concat(thread.Key.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' ? ch : '_'));
            string file = Path.Combine(QueueDir, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}_{trigger}_{safe}.jsonl");
            PersistedThreads.WriteSnapshot(thread, file, from);
            lastRun[thread.Key]          = DateTime.UtcNow;
            lastHistoryCount[thread.Key] = messages;
            PersistedThreads.SetEngramSwept(thread.Key, messages);
            if (ConversationCount(SnapshotHistory(thread)) <= messages)
                thread.EngramProcessed = true;
            Shared.Logger.LogInformation("[Engram] [{ThreadKey}] queued a snapshot ({Trigger}): {New} new message(s), {Queued} snapshot(s) waiting.",
                thread.Key, trigger, messages - from, QueuedSnapshots().Count);
            return true;
        }
    }

    internal bool HasWork
    {
        get
        {
            lock (pendingQueue)
                if (pendingQueue.Count > 0)
                    return true;
            // Replays and reworks count too: a dream that saw only conversation sweeps started while a whole-brain job waited.
            return !sweepingThreads.IsEmpty || !reflexDraining.IsEmpty
                || (Directory.Exists(QueueDir) && (QueuedSnapshots().Count > 0 || QueuedReplays().Count > 0 || QueuedReworks().Count > 0));
        }
    }

    internal static List<string> QueuedSnapshots() =>
        Directory.EnumerateFiles(QueueDir, "*.jsonl").Order(StringComparer.Ordinal).ToList();

    internal static (string Key, string Trigger) SnapshotInfo(string file)
    {
        string[] parts = Path.GetFileNameWithoutExtension(file).Split('_', 3);
        string trigger = parts.Length > 1 ? parts[1] : "queued";
        return (PersistedThreads.ReadSnapshotMeta(file)?.Key ?? (parts.Length > 2 ? parts[2] : file), trigger);
    }

    // One that fails stays first in line.
    internal async Task<bool> SweepSnapshot(string file)
    {
        PersistedThreads.Meta? meta = PersistedThreads.ReadSnapshotMeta(file);
        ThreadPipeline pipeline = Enum.TryParse(meta?.Pipeline, out ThreadPipeline p) ? p : ThreadPipeline.Dialogue;
        Thread snapshot = new(pipeline, meta?.Key ?? "");
        if (meta is null || !PersistedThreads.RestoreFile(meta.Key, file, snapshot))
        {
            Shared.Logger.LogWarning("[Engram] unreadable snapshot {File} — dropped.", Path.GetFileName(file));
            DropSnapshot(file);
            return true;
        }
        bool done = await RunEngram(meta.Key, SnapshotInfo(file).Trigger, force: true, saved: snapshot, from: meta.EngramSwept ?? 0);
        if (done)
            DropSnapshot(file);
        return done;
    }

    internal static void DropSnapshot(string file)
    {
        try { File.Delete(file); } catch (Exception ex) { Shared.Logger.LogWarning("[Engram] could not remove snapshot {File}: {Err}", Path.GetFileName(file), ex.Message); }
    }

    // Only a sweep that got its extraction back calls this, so a failed one is retried.
    private void MarkSwept(string threadKey, int conversationCount)
    {
        lock (lastRun)
        {
            lastRun[threadKey]          = DateTime.UtcNow;
            lastHistoryCount[threadKey] = conversationCount;
        }
    }

    internal async Task<List<(string Entity, bool IsNew, string Excerpt, bool Sensitive)>> DebugExtractOnly(string threadKey)
    {
        List<ThreadItem> allItems = threads.TryGetValue(threadKey, out Thread? dialogueThread) ? SnapshotHistory(dialogueThread) : new List<ThreadItem>();
        List<ThreadItem> conversationItems = allItems.Where(i => i is LLM.Prompt or Response).ToList();
        // Treated as a fresh, first-ever sweep.
        List<ThreadItem> recentItems = conversationItems;

        string transcript = BuildTranscript(recentItems);
        string contextSummary = context?.GetContext(threadKey) ?? string.Empty;
        List<ExtractedEntity> entities = await ExtractAsync(transcript, contextSummary) ?? new();
        return entities.Select(e => (e.Entity, e.IsNew, e.Excerpt, e.Sensitive)).ToList();
    }
    /// ##########################


    /// ##########################
    ///     Stage 2: extract
    /// ##########################
    // An invented compound title once let two notes split one person.
    private readonly record struct ExtractedEntity(string Entity, bool IsNew, string Excerpt, bool Sensitive,
        string Kind = "entity", string Theme = "", string Involves = "", string Date = "", bool Correction = false, string Thought = "", int Retries = 0);

    private const int EXTRACT_CHUNK_CHARS = 1600;

    // The caller must not treat null as nothing to remember.
    private async Task<List<ExtractedEntity>?> ExtractAsync(string transcript, string contextSummary, bool code = false, string? project = null)
    {
        if (code || transcript.Length <= EXTRACT_CHUNK_CHARS)
            return Tidy(await ExtractChunkAsync(transcript, contextSummary, code, project), transcript);

        List<ExtractedEntity> all = new();
        bool failed = false;
        StringBuilder chunk = new();
        async Task Flush()
        {
            if (chunk.ToString().Trim().Length == 0)
                return;
            if (!failed && await ExtractChunkAsync(chunk.ToString(), contextSummary, code, project) is { } found)
                all.AddRange(found);
            else
                failed = true;
            chunk.Clear();
        }
        // A chunk starting mid-message would lose who is speaking.
        string label = "";
        foreach (string paragraph in transcript.Split("\n\n"))
        {
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(paragraph, @"^([^\n:]{1,40}): ");
            if (m.Success)
                label = m.Groups[1].Value;
            foreach (System.Text.RegularExpressions.Match inner in System.Text.RegularExpressions.Regex.Matches(paragraph, @"^([A-Za-z][^\n:]{0,39}): ", System.Text.RegularExpressions.RegexOptions.Multiline))
                label = inner.Groups[1].Value;
            if (chunk.Length > 0 && chunk.Length + paragraph.Length > EXTRACT_CHUNK_CHARS)
                await Flush();
            if (chunk.Length == 0 && !m.Success && label.Length > 0)
                chunk.Append(label).Append(" (continued): ");
            chunk.Append(paragraph).Append("\n\n");
        }
        await Flush();
        return failed ? null : Tidy(all, transcript);
    }

    // Two chunks, or two passes over one call, often name the same person or fact. One note per name, with no line kept twice.
    private static List<ExtractedEntity>? Tidy(List<ExtractedEntity>? found, string transcript)
    {
        if (found is null)
            return null;
        List<ExtractedEntity> kept = new();
        foreach (ExtractedEntity entity in found)
        {
            if (OnlyRuledOut(entity.Entity, transcript))
                continue;
            int at = kept.FindIndex(k => string.Equals(k.Entity, entity.Entity, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                kept.Add(entity);
                continue;
            }
            ExtractedEntity first = kept[at];
            if (AddsNothing(first.Excerpt, entity.Excerpt))
                continue;
            kept[at] = first with
            {
                Excerpt    = $"{first.Excerpt}\n{entity.Excerpt}",
                Sensitive  = first.Sensitive || entity.Sensitive,
                Correction = first.Correction || entity.Correction
            };
        }
        return kept;
    }

    // "The name is A, not B" is about A: a name only ever said to rule it out gets no note.
    private static bool OnlyRuledOut(string name, string transcript)
    {
        string escaped = System.Text.RegularExpressions.Regex.Escape(name);
        int Count(string pattern) => System.Text.RegularExpressions.Regex.Matches(transcript, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
        int said = Count($@"\b{escaped}\b");
        return said > 0 && Count($@"\bnot\s+{escaped}\b") == said;
    }

    private static readonly System.Text.RegularExpressions.Regex lineWords = new(@"[a-z0-9']+", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // The second says nothing the first doesn't. One changed word is enough to keep both: it may be the corrected date or place.
    private static bool AddsNothing(string first, string second) =>
        lineWords.Matches(second).Select(m => m.Value.ToLowerInvariant()).ToHashSet()
            .IsSubsetOf(lineWords.Matches(first).Select(m => m.Value.ToLowerInvariant()));

    private async Task<List<ExtractedEntity>?> ExtractChunkAsync(string transcript, string contextSummary, bool code = false, string? project = null)
    {
        string context = string.IsNullOrWhiteSpace(contextSummary)
            ? ""
            : ResolveTemplate("ContextBlock", "", ("contextSummary", contextSummary));

        object requestBody = new
        {
            model    = "local",
            messages = new[]
            {
                new { role = MessageRole.System, content = (code
                        ? ResolveTemplate("CodeExtractSystem", CodePrompts.EXTRACT_SYSTEM, ("projectNote", ProjectNoteName(project)))
                        : ResolveTemplate("ExtractSystem", "")) + "\n<|think_off|>" },
                new { role = MessageRole.User,   content = code
                        ? ResolveTemplate("CodeExtractTask", CodePrompts.EXTRACT_TASK, ("context", context), ("transcript", transcript))
                        : ResolveTemplate("ExtractTask", "", ("context", context), ("transcript", transcript)) }
            },
            stream      = false,
            max_tokens  = EXTRACT_MAX_TOKENS,
            temperature = EXTRACT_TEMPERATURE,
            thinking             = false,
            enable_thinking      = false,
            chat_template_kwargs = new { enable_thinking = false }
        };

        try
        {
            using HttpResponseMessage response = await AskBetweenCalls(requestBody);
            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(json);
            string content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            return ParseExtracted(content);
        }
        catch (Exception ex)
        {
            if (serverFailures == 0)
                Shared.Logger.LogWarning("[Engram] Extraction failed ({Error}).", ex.Message);
            else
                Shared.Logger.LogDebug("[Engram] Extraction failed ({Error}).", ex.Message);
            return null;
        }
    }

    // The model may wrap the array in prose or a fenced block despite instructions.
    private static List<ExtractedEntity> ParseExtracted(string content)
    {
        int start = content.IndexOf('[');
        int end   = content.LastIndexOf(']');
        if (start < 0)
            return new();

        if (end > start)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(content[start..(end + 1)]);
                return doc.RootElement.EnumerateArray().Select(ToEntity).OfType<ExtractedEntity>().ToList();
            }
            catch (JsonException ex)
            {
                Shared.Logger.LogWarning("[Engram] Extraction output isn't valid JSON ({Error}) — salvaging the complete entries.", ex.Message);
            }
        }

        List<ExtractedEntity> salvaged = new();
        foreach (string obj in JsonObjectSalvage.CompleteObjects(content))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(obj);
                if (ToEntity(doc.RootElement) is { } entity)
                    salvaged.Add(entity);
            }
            catch (JsonException) { /* a malformed entry — skip just that one */ }
        }
        Shared.Logger.LogInformation("[Engram] Salvaged {Count} entit{Suffix} from a truncated extraction.", salvaged.Count, salvaged.Count == 1 ? "y" : "ies");
        return salvaged;
    }

    private static ExtractedEntity? ToEntity(JsonElement el)
    {
        string entity    = el.TryGetProperty("entity",    out JsonElement e) ? e.GetString() ?? "" : "";
        string excerpt   = el.TryGetProperty("excerpt",   out JsonElement x) ? x.GetString() ?? "" : "";
        bool   isNew     = el.TryGetProperty("is_new",    out JsonElement n) && n.ValueKind == JsonValueKind.True;
        bool   sensitive = el.TryGetProperty("sensitive", out JsonElement s) && s.ValueKind == JsonValueKind.True;
        string Text(string prop) => el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string involves = el.TryGetProperty("involves", out JsonElement inv) && inv.ValueKind == JsonValueKind.Array
            ? string.Join(", ", inv.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()))
            : Text("involves");
        bool correction = el.TryGetProperty("correction", out JsonElement cor) && cor.ValueKind == JsonValueKind.True;
        string kind = Text("kind").ToLowerInvariant() is "event" or "relationship" or "topic" ? Text("kind").ToLowerInvariant() : "entity";
        return entity.Length > 0 && excerpt.Length > 0 ? new ExtractedEntity(entity, isNew, excerpt, sensitive, kind, Text("theme"), involves, Text("date"), correction, Text("thought")) : null;
    }
    /// ##########################


    /// ##########################
    ///     Stage 3: save
    /// ##########################
    private readonly record struct ResolvedEntity(string Entity, string ExistingBlock, HashSet<string> AllowedNames, string AllowedPrefix);

    // Exact match only: a fuzzy match once let a write land on the wrong note.
    private static ResolvedEntity ResolveEntity(ExtractedEntity entity)
    {
        Note? note = Brain.GetNote(entity.Entity);
        string block = note is not null
            ? $"A note with this name exists: '{note.Name}'. Read it (recall_memory) before deciding where this belongs."
            : "No note has exactly this name. Search (search_brain) in case it's already known under another name, or is a detail of a note that already exists.";
        if (entity.Sensitive)
            block += "\nThis is private. Keep it with everything else about its subject, in its own short `> [!sensitive]` paragraph covering only that fact.";
        return new ResolvedEntity(entity.Entity, block, new HashSet<string>(StringComparer.OrdinalIgnoreCase), note?.Name ?? "");
    }

    // edit_memory is confined to each entity's own pre-resolved names.
    private Thread EngramThread(string threadKey)
    {
        Thread Make(Thread? parent, string key)
        {
            Thread t = new(ThreadPipeline.Dialogue, key)
            {
                Internal = true, KeepToolHistory = true, Parent = parent, Code = parent is null ? null : "engram", OwnerAgent = Name, Label = "Engram",
            };
            t.FilesystemRoot = Brain.VaultRoot;
            t.IsBrainVault   = true;
            t.Ct             = CancellationToken.None;
            new SearchBrain().Register(t);
            new RecallMemory().Register(t);
            new Neighbours().Register(t);
            new MemoriesOn().Register(t);
            new CreateMemory(parent, threadKey).Register(t);
            new EditMemory(thread: parent, conversationKey: threadKey).Register(t);
            new DeleteMemory().Register(t);
            new MergeNotesTool().Register(t);
            return t;
        }
        Thread? chat = threads.GetValueOrDefault(threadKey);
        return chat is null ? Make(null, $"engram:{threadKey}:{Guid.NewGuid():N}") : chat.GetOrCreateChild("engram", Name, () => Make(chat, $"{chat.Key}:engram"));
    }

    private async Task<(int Commits, int Blocked)> SaveAllAsync(string threadKey, List<ExtractedEntity> entities, string speaker, string conversationDate, bool code = false, string? project = null, bool reflex = false, Thread? source = null)
    {
        if (entities.Count == 0)
            return (0, 0);

        // Picks up any commits made just before this sweep started.
        Brain.Index();
        List<ResolvedEntity> resolved = entities.Select(ResolveEntity).ToList();

        StringBuilder   entityBlocks    = new();
        // So the note gets one combined edit and one commit.
        IEnumerable<IGrouping<string, int>> byNote = Enumerable.Range(0, resolved.Count)
            .GroupBy(i => resolved[i].AllowedPrefix.Length > 0 ? resolved[i].AllowedPrefix : resolved[i].Entity, StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, int> group in byNote)
        {
            // So its marking instruction isn't lost in the merge.
            ResolvedEntity r = resolved[group.OrderByDescending(i => entities[i].Sensitive).First()];
            string excerpts = string.Join("\n\n", group.Select(i => entities[i].Excerpt).Distinct());
            string header   = string.Join(" / ", group.Select(i => entities[i].Entity).Distinct(StringComparer.OrdinalIgnoreCase));
            ExtractedEntity lead = entities[group.OrderByDescending(i => entities[i].Correction).First()];
            string meta = $"Kind: {lead.Kind}" + (lead.Theme.Length > 0 ? $" · Theme: {lead.Theme}" : "") + (lead.Involves.Length > 0 ? $" · Involves: {lead.Involves}" : "")
                        + (lead.Date.Length > 0 ? $" · Date: {lead.Date}" : "");
            string note = lead.Correction ? "\nCORRECTION: the speaker said the older version of this is wrong, out of date or replaced by something newer. Find it, on this note or another. If it was simply wrong, replace it. If it was true until now and has changed, write the new fact and keep the old as \"(previously: <old>, until <date>)\" on the same line." : "";
            string thought = string.Join(" ", group.Select(i => entities[i].Thought).Where(t => t.Length > 0));
            if (thought.Length > 0)
                note += $"\nMARGIN THOUGHT to leave beside the fact it relates to (as a thought, never as a fact): {thought}";
            string groupHint = "";
            entityBlocks.Append($"### {header}\n{meta}{note}{groupHint}\n{r.ExistingBlock}\n\nWhat was said (speaker: {speaker}):\n{excerpts}\n\n");
        }

        // It remembers what it read across sweeps of the same chat.
        Thread mini = EngramThread(threadKey);
        await mini.RunLock.WaitAsync();
        try
        {
        mini.EngramReflex = reflex;
        int historyBefore = mini.History.Count;

        string task = code
            ? ResolveTemplate("CodeSaveTask", CodePrompts.SAVE_TASK,
                ("entities",    entityBlocks.ToString().TrimEnd()),
                ("date",        conversationDate),
                ("projectNote", ProjectNoteName(project)))
            : ResolveTemplate("SaveTask", "",
                ("entities", entityBlocks.ToString().TrimEnd()),
                ("date",     conversationDate));
        if (!code) task = reflex
            ? RecentConversation(threadKey, true) + "\n\nHEADLINE: the chat noted these facts as what changed in the conversation above. Change only this, writing from the conversation, not from the headline's wording.\n\n" + task
            : task + RecentConversation(threadKey, false, source);

        await Prompt(mini, task, new PromptOptions
        {
            Username = "system",
            OnDelta  = async _ =>
            {
                Notify?.Invoke(mini.Key);
                await Task.CompletedTask;
            },
        });

        // So one turn covering several entities still pairs correctly.
        List<TraceStep> trace = mini.History.Skip(historyBefore).OfType<Response>().SelectMany(r => r.Trace ?? Enumerable.Empty<TraceStep>()).ToList();
        int commits = 0, blocked = 0;
        for (int i = 0; i < trace.Count; i++)
        {
            if (trace[i].Kind != TraceKind.ToolCall || trace[i].Name is not ("create_memory" or "edit_memory"))
                continue;
            string toolName = trace[i].Name!;
            string? name = null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trace[i].Args ?? "{}");
                name = doc.RootElement.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
            }
            catch { }

            TraceStep? result = trace.Skip(i + 1).FirstOrDefault(s => s.Kind == TraceKind.ToolResult && s.Name == toolName);
            bool wasBlocked = result?.Text?.StartsWith("[Blocked]", StringComparison.Ordinal) ?? false;
            if (wasBlocked)
            {
                blocked++;
                Shared.Logger.LogWarning("[Engram] [{ThreadKey}] {Tool} blocked for '{Name}' — scope guard rejected it.", threadKey, toolName, name ?? "(unknown)");
            }
            else
            {
                commits++;
            }
        }

        return (commits, blocked);
        }
        finally
        {
            mini.EngramReflex = false;
            mini.RunLock.Release();
        }
    }
    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    private static string NoMd(string path) => path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? path[..^3] : path;

    // A link to a missing note is kept: it marks what the brain is missing.
    private static void CleanLinks()
    {
        Shape("Link up notes after a conversation");
        MaybeQueueCurate();
    }
    /// ##########################


    /// ##########################
    ///     Reflex: one fact, one note, right now
    /// ##########################
    // Changes just that one note, without a full sweep.
    internal override string OnToolResult(Thread thread, ToolTurnState state, string toolName, string argsJson, string result)
    {
        string text = base.OnToolResult(thread, state, toolName, argsJson, result);
        if (toolName == "recall_memory")
        {
            try { if (JsonDocument.Parse(argsJson).RootElement.TryGetProperty("name", out JsonElement rn) && rn.GetString() is { Length: > 0 } read) thread.BrainReads.Add(read); } catch { }
        }
        return text;
    }

    // Far more than the walk's eight calls before the breaker.
    internal override int? EpochToolCeiling => 40;

    private readonly ConcurrentDictionary<string, List<ExtractedEntity>> reflexQueue = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> reflexDraining = new(StringComparer.OrdinalIgnoreCase);

    // Several facts said in one breath are saved together.
    internal Task Remember(string threadKey, string about, string fact, bool correction)
    {
        if (!IsEnabled)
            return Task.CompletedTask;
        ExtractedEntity entity = new(about.Trim().Equals("Ari", StringComparison.OrdinalIgnoreCase) ? "ARI" : about.Trim(), false, fact.Trim(), false, Correction: correction);
        List<ExtractedEntity> queue = reflexQueue.GetOrAdd(threadKey, _ => new());
        lock (queue)
            queue.Add(entity);
        if (reflexDraining.TryAdd(threadKey, 0))
            _ = Task.Run(() => DrainReflex(threadKey, queue));
        return Task.CompletedTask;
    }

    private async Task DrainReflex(string threadKey, List<ExtractedEntity> queue)
    {
        try
        {
            while (true)
            {
                // Lets the rest of a burst arrive.
                await Task.Delay(2500);
                List<ExtractedEntity> batch;
                lock (queue)
                {
                    batch = queue.ToList();
                    queue.Clear();
                }
                if (batch.Count == 0)
                    break;
                await reflexLock.WaitAsync();
                try
                {
                    Shared.Logger.LogInformation("[Engram] [{ThreadKey}] reflex: {Count} fact(s) about {About}", threadKey, batch.Count, string.Join(", ", batch.Select(b => b.Entity).Distinct()));
                    await SaveAllAsync(threadKey, batch, SpeakerOf(threadKey), DateTime.Now.ToString("yyyy-MM-dd"), reflex: true);
                }
                catch (Exception ex)
                {
                    // The server can fail for a moment, so the facts are kept and retried.
                    Shared.Logger.LogWarning("[Engram] reflex failed ({Error}); will retry.", ex.Message);
                    bool giveUp = batch.All(b => b.Retries >= 3);
                    if (!giveUp)
                    {
                        lock (queue)
                            queue.AddRange(batch.Select(b => b with { Retries = b.Retries + 1 }));
                        await Task.Delay(REFLEX_RETRY_MS);
                    }
                    else
                        Shared.Logger.LogError("[Engram] gave up saving {Count} fact(s) after retries: {About}", batch.Count, string.Join(", ", batch.Select(b => b.Entity)));
                }
                finally { reflexLock.Release(); }
            }
        }
        finally
        {
            reflexDraining.TryRemove(threadKey, out _);
            lock (queue)
            {
                if (queue.Count > 0 && reflexDraining.TryAdd(threadKey, 0))
                    _ = Task.Run(() => DrainReflex(threadKey, queue));
            }
        }
    }

    private const int REFLEX_RETRY_MS = 20000;
    private const int SOURCE_ITEMS = 10;
    private const int SOURCE_CHARS = 9000;

    // The facts above are a summary, so the raw turns go with them.
    private string RecentConversation(string threadKey, bool leading, Thread? source = null)
    {
        if ((source ?? threads.GetValueOrDefault(threadKey)) is not { } chat)
            return "";
        List<ThreadItem> recent = chat.History.Where(i => i is LLM.Prompt or Response).TakeLast(SOURCE_ITEMS).ToList();
        string text = BuildTranscript(recent);
        if (text.Length > SOURCE_CHARS)
            text = text[^SOURCE_CHARS..];
        return text.Trim().Length == 0 ? "" :
            (leading ? "" : "\n\n") + "THE CONVERSATION ITSELF, word for word (the most recent turns). Any facts noted for you were written in someone else's words and may be wrong or coloured; this is the source of truth. "
          + "Check every fact against it, write from what the person actually said (their words and facts, never ARI's phrasing or opinions), and where the two disagree, trust this:\n"
          + text;
    }

    private string SpeakerOf(string threadKey) =>
        threads.GetValueOrDefault(threadKey)?.History.OfType<Prompt>().Select(p => p.AuthorName).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)) ?? ReadStoredUserName() ?? "the user";

    private static readonly HashSet<string> selfWords = new(StringComparer.OrdinalIgnoreCase) { "master", "the master", "master user", "the master user", "user", "the user", "me", "myself", "i", "owner", "the owner", "my" };
    private static readonly HashSet<string> roleWords = new(StringComparer.OrdinalIgnoreCase)
        { "partner", "boyfriend", "girlfriend", "brother", "sister", "mum", "mom", "dad", "mother", "father", "friend", "wife", "husband", "boss", "colleague", "manager", "son", "daughter", "parents", "family" };

    internal (string? Name, string? Error) ResolveAbout(string threadKey, string about)
    {
        string a = about.Trim();
        if (selfWords.Contains(a))
            return (SpeakerOf(threadKey), null);
        if (roleWords.Contains(a) || roleWords.Contains(a.TrimStart("my ".ToCharArray()).Trim()))
            return (null, "Use their actual name. If you don't know it, record this as a fact about the user instead (about: the user's own name).");
        if (a.Contains(" and ", StringComparison.OrdinalIgnoreCase) || a.Contains(',') || a.Contains('&') || a.Contains('/'))
            return (null, "One person, place or thing per call. Call again for each of them.");
        return (a, null);
    }
    /// ##########################


    /// ##########################
    ///     Starting ARI: finish the conversations she closed on before Engram reached them
    /// ##########################
    private int sweepingSaved;

    internal void QueueUnsweptSaved()
    {
        if (Interlocked.Exchange(ref sweepingSaved, 1) == 1)
            return;
        try
        {
            foreach (PersistedThreads.Meta meta in PersistedThreads.ListMeta())
            {
                if (meta.EngramSwept is not int swept || meta.Messages is not int messages || swept >= messages)
                    continue;
                // Reopened, so its own sweeps cover it.
                if (threads.ContainsKey(meta.Key))
                    continue;
                Thread saved = new(ThreadPipeline.Dialogue, meta.Key);
                if (!PersistedThreads.Restore(meta.Key, saved) || !MaySweep(saved))
                    continue;
                MarkHistoryRestored(meta.Key, swept);
                Shared.Logger.LogInformation("[Engram] [{ThreadKey}] {Count} message(s) were never swept before ARI closed — queuing them.", meta.Key, messages - swept);
                try { TakeSnapshot(saved, "start-up"); }
                catch (Exception ex) { Shared.Logger.LogWarning("[Engram] start-up snapshot failed for {Key}: {Error}", meta.Key, ex.Message); }
            }
        }
        finally { Interlocked.Exchange(ref sweepingSaved, 0); }
    }
    /// ##########################


    /// ##########################
    ///     Code threads
    /// ##########################
    private static string ProjectNoteName(string? project) => string.IsNullOrWhiteSpace(project) ? "" : $"Projects/{project.Trim()}";

    private static string? ProjectNameFor(Thread thread)
    {
        if (!string.IsNullOrWhiteSpace(thread.ProjectName))
            return thread.ProjectName.Trim();
        string? folder = thread.FilesystemRoot is { } root ? Path.GetFileName(root.TrimEnd('/', '\\')) : null;
        return string.IsNullOrWhiteSpace(folder) ? null : folder;
    }

    private const string PROJECT_LEARN_SYSTEM =
        "You keep the notes on a project. You are shown its notes so far and a conversation that took place in it. Write down what the conversation settled or established about the project that the notes don't " +
        "already say, and that someone picking the project up later would need: decisions with their reasons, how a part works, problems and what fixed them, what is left to do. " +
        "One line each, starting with '- ', short and specific. Only what was agreed, done or stated as fact, never a suggestion nobody took up. Nothing about the people, and nothing private. " +
        "If something changes what a note says, write the new fact and what it replaces. If there is nothing to add, write exactly: NOTHING";

    // Asking ARI to save notes as she talks wasn't enough: she agreed to a decision and moved on. This only ever adds, so it can't lose what she or the owner wrote.
    private async Task LearnAboutProject(string projectId, string projectName, string transcript)
    {
        const string NOTE = "Learned along the way";
        if (Modules.Projects?.List().Any(p => p.Id == projectId) != true)
            return;
        List<ProjectKnowledge.KnowledgeNote> notes = ProjectKnowledge.List(projectId);
        string known = notes.Count == 0 ? "(none yet)" : string.Join("\n\n", notes.Select(n => $"### {n.Title}\n{n.Text.Trim()}"));
        string answer = await CompleteSummary(PROJECT_LEARN_SYSTEM, $"PROJECT: {projectName}\n\nNOTES SO FAR:\n{known}\n\nCONVERSATION:\n{transcript}");
        string existing = ProjectKnowledge.Get(projectId, NOTE)?.Text.TrimEnd() ?? "";
        List<string> lines = answer.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("- ") && l.Length > 4)
            .Select(l => l[2..].Trim()).Where(l => !existing.Contains(l, StringComparison.OrdinalIgnoreCase)).ToList();
        if (lines.Count == 0)
            return;
        string added = string.Join('\n', lines.Select(l => $"- {DateTime.Now:d MMM yyyy}: {l}"));
        string? problem = ProjectKnowledge.Save(projectId, NOTE, existing.Length == 0 ? added : existing + "\n" + added);
        if (problem is null)
            Shared.Logger.LogInformation("[Engram] added {Count} line(s) to the notes on project {Project}.", lines.Count, projectId);
        else
            Shared.Logger.LogWarning("[Engram] couldn't add to the notes on project {Project}: {Problem}", projectId, problem);
    }

    private Task<string> GenerateCodeSummary(string transcript, string speaker, string? project) =>
        CompleteSummary(
            ResolveTemplate("CodeLogSummarySystem", CodePrompts.LOG_SUMMARY_SYSTEM, ("project", string.IsNullOrWhiteSpace(project) ? "the project" : $"[[{project.Trim()}]]")),
            $"Summarise this coding session by {speaker}:\n\n{transcript}");

    private Task<string> GenerateConversationSummary(string transcript, string speaker) =>
        CompleteSummary(
            ResolveTemplate("LogSummarySystem",
                "You write one entry in ARI's log for the day. Say what was discussed: every topic, with the specifics that matter (names, numbers, dates, decisions, plans, how the person seemed to feel), in short past-tense sentences or a few bullets. Third person, refer to the user by name. It is a summary of the information, never a script, so no 'then she said' and no quotes. Link only the three to five main subjects of the conversation with [[wikilinks]], each once; other names stay plain words. Put anything personal, private or intimate (health, intimate life, legal matters, anything they asked to keep private) in its own line starting '> [!sensitive]' so it can be left out when needed. Never mention the assistant. No preamble."),
            ResolveTemplate("LogSummaryTask", "Summarise this conversation with {speaker}:\n\n{transcript}",
                ("speaker", speaker), ("transcript", transcript)));

    // These go straight to the model rather than through a turn, so they wait for calls here.
    private Task<HttpResponseMessage> AskBetweenCalls(object body) => CallQuiet.Run(async stop =>
    {
        using HttpRequestMessage request = new(HttpMethod.Post, $"{Endpoint}/v1/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        return await httpClient.SendAsync(request, stop);
    });

    private async Task<string> CompleteSummary(string system, string user)
    {
        object requestBody = new
        {
            model    = "local",
            messages = new[]
            {
                new { role = MessageRole.System, content = system + "\n<|think_off|>" },
                new { role = MessageRole.User,   content = user }
            },
            stream      = false,
            max_tokens  = LOG_SUMMARY_MAX_TOKENS,
            temperature = EXTRACT_TEMPERATURE,
            thinking             = false,
            enable_thinking      = false,
            chat_template_kwargs = new { enable_thinking = false }
        };

        try
        {
            using HttpResponseMessage response = await AskBetweenCalls(requestBody);
            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement choice = doc.RootElement.GetProperty("choices")[0];
            string text = choice.GetProperty("message").GetProperty("content").GetString()?.Trim() ?? "";
            if (choice.TryGetProperty("finish_reason", out JsonElement finish) && finish.GetString() == "length")
            {
                Shared.Logger.LogInformation("[Engram] Summary hit the token cap — keeping only the finished part.");
                text = TrimToLastComplete(text);
            }
            return text;
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[Engram] Summary generation failed: {Err}", ex.Message);
            return "";
        }
    }

    // Keeps the whole lines before the cut.
    private static string TrimToLastComplete(string text)
    {
        string t = text.TrimEnd();
        if (t.Length == 0 || ".!?)]\"'".Contains(t[^1]))
            return t;
        int newline = t.LastIndexOf('\n');
        string head = newline >= 0 ? t[..newline] : "";
        string last = newline >= 0 ? t[(newline + 1)..] : t;
        int stop = new[] { last.LastIndexOf(". "), last.LastIndexOf("! "), last.LastIndexOf("? ") }.Max();
        string finished = stop > 0 ? last[..(stop + 1)] : "";
        return (finished.Length > 0 ? (head.Length > 0 ? head + "\n" : "") + finished : head).TrimEnd();
    }

    // The real time range, so a late sweep doesn't stamp the wrong time.
    private static void AppendToConversationLog(DateTime day, string summary, DateTime start, DateTime end, string label = "Conversation")
    {
        string noteName = Brain.DailyNoteName(day);
        string relativePath = Brain.PathFor(noteName);
        string path = Path.Combine(Brain.VaultRoot, relativePath);
        string existing = File.Exists(path) ? File.ReadAllText(path) : "";

        string timeRange = start.ToString("HH:mm") == end.ToString("HH:mm")
            ? start.ToString("HH:mm")
            : $"{start:HH:mm}–{end:HH:mm}";
        string entry = $"\n\n---\n### {timeRange} — {label}\n{summary}";
        List<string> touched = [relativePath];
        if (existing.Length > 0)
        {
            File.AppendAllText(path, entry);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string stamp = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
            string title = Path.GetFileNameWithoutExtension(path);
            string monthNote = Path.GetDirectoryName(noteName)!.Replace('\\', '/');
            File.WriteAllText(path, $"---\ncreated: {stamp}\nupdated: {stamp}\ntype: discussion\n---\n# {title}\n\n**Parent:** [[{monthNote}]]{entry}");
            touched.AddRange(EnsureConversationHubs(day, stamp));
        }
        Brain.Index();
        GitCommitBrain($"Conversation log: {label.ToLowerInvariant()} — {day:yyyy-MM-dd}", touched);
    }

    // Created on first use so the note is never orphaned.
    private static IEnumerable<string> EnsureConversationHubs(DateTime day, string stamp)
    {
        string yearNote  = $"Conversations/{day.Year}";
        string monthNote = Path.GetDirectoryName(Brain.DailyNoteName(day))!.Replace('\\', '/');
        string monthName = day.ToString("MMMM", System.Globalization.CultureInfo.InvariantCulture);
        (string note, string parent, string heading, string blurb)[] hubs =
        [
            (yearNote,  "Conversations", day.Year.ToString(),           $"{day.Year} conversations, by month."),
            (monthNote, yearNote,        $"{monthName} {day.Year}",     $"{monthName} {day.Year} conversations."),
        ];
        foreach ((string note, string parent, string heading, string blurb) in hubs)
        {
            string relative = Brain.PathFor(note);
            string full = Path.Combine(Brain.VaultRoot, relative);
            if (File.Exists(full))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, $"---\ntype: hub\ncreated: {stamp}\nupdated: {stamp}\n---\n# {heading}\n\n**Parent:** [[{parent}]]\n\n{blurb}\n\n## Directory\n\n## Members\n");
            yield return relative;
        }
    }

    // git add -A would sweep in unrelated changes.
    private static void GitCommitBrain(string message, IEnumerable<string> relativePaths)
    {
        try
        {
            string vault = Brain.VaultRoot;
            AriGit.Run(vault, ["add", "--", .. relativePaths]);
            AriGit.Commit(vault, message);
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[Engram] Git commit for code summary failed: {Err}", ex.Message);
        }
    }
    /// ##########################


    /// ##########################
    ///     Classify (unchanged)
    /// ##########################
    internal static string? ReadStoredUserName()
    {
        try
        {
            string path = Path.Combine(Paths.PersistentData, "username.txt");
            if (!File.Exists(path))
                return null;
            string name = File.ReadAllText(path).Trim();
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch { return null; }
    }

    private const int CODE_TURN_MAX_CHARS = 2500;

    // Engram records what was done, not the code itself.
    private static readonly System.Text.RegularExpressions.Regex codeFence =
        new("```.*?```", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string ForCodeTranscript(string text)
    {
        string prose = codeFence.Replace(text, "[code omitted]").Trim();
        return prose.Length <= CODE_TURN_MAX_CHARS ? prose : prose[..CODE_TURN_MAX_CHARS] + " […]";
    }

    private const string GARBLED_NOTE = "[Voice: this came through badly garbled";

    private static string BuildTranscript(IEnumerable<ThreadItem> items, bool code = false)
    {
        StringBuilder sb = new();
        Dictionary<string, string> lastSaid = new(StringComparer.OrdinalIgnoreCase);
        foreach (ThreadItem item in items)
        {
            switch (item)
            {
                case Prompt u:
                    if (u.Text.Contains(GARBLED_NOTE, StringComparison.Ordinal))
                        break;
                    // Words the recogniser was unsure of are marked, so a guess can't become a fact.
                    string text = VoiceNotes.MaskUnsure(u.Text);
                    // Without it a message with only an attachment reads as empty.
                    string attached = string.Join("\n\n", (u.Attachments ?? new()).Where(a => !a.IsImage && !string.IsNullOrWhiteSpace(a.Content)).Select(a => a.Content.Trim()));
                    string said = string.IsNullOrWhiteSpace(attached) ? text : $"{attached}\n\n{text}".Trim();
                    // By name only, so a note can keep one they want remembered.
                    foreach (Attachment picture in (u.Attachments ?? new()).Where(a => a.IsImage))
                        said += $"\n[picture they sent: {picture.Name}]";
                    // Documents and pages they sent, read after the message arrived.
                    foreach (SourceText source in u.Sources)
                        said += $"\n\n[{(source.Kind == "link" ? "the page they linked" : "the file they sent")}: {source.Name}]\n{source.Text}";
                    if (said.Length > 0 && lastSaid.TryGetValue(u.AuthorName ?? "", out string? previous) && previous == said)
                        break;
                    lastSaid[u.AuthorName ?? ""] = said;
                    sb.AppendLine($"{u.AuthorName}: {(code ? ForCodeTranscript(said) : said)}");
                    break;
                case Response r:
                    sb.AppendLine($"ARI: {(code ? ForCodeTranscript(r.ContentText) : r.ContentText)}");
                    break;
            }
        }
        return sb.ToString();
    }
    /// ##########################
}
