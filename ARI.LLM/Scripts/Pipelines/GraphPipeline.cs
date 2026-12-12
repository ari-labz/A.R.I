using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ARI.BrainVault;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal sealed class GraphPipeline : Pipeline
{
    // Texting for chats, talking for voice.
    private readonly Dialogue                             textingAgent;
    private readonly Memory? memory;
    private readonly Context? context;
    private readonly Engram? engram;
    private readonly IReadOnlyDictionary<string, CustomAgent> customAgents;

    private readonly Func<string?, PipelineGraph> graphFor;

    private readonly Func<string, PipelineGraph?> pipelineById;

    private const int MAX_DEPTH = 8;

    private const string RECALL_CODE = "memory";

    // A little over the ~200 words its prompt asks for, so a ramble can't flood Dialogue.
    private const int RECALL_MAX_TOKENS = 450;

    private static readonly string[] dialogueOwnTokens = ["history", "memories", "memory"];


    internal event Action<string>? ThreadBufferFull;
    internal event Action<string>? ThreadBecameInactive;

    protected override Agent PrimaryAgent => textingAgent;
    protected override string PipelineName => "Graph";

    internal GraphPipeline(
        Dialogue textingAgent, Memory? memory, Context? context, Engram? engram,
        IReadOnlyDictionary<string, CustomAgent> customAgents,
        Func<string?, PipelineGraph> graphFor,
        Func<string, PipelineGraph?> pipelineById,
        ConcurrentDictionary<string, CancellationTokenSource> processingThreads,
        ConcurrentDictionary<string, LiveCallInfo>             liveCalls,
        Action<string>                                          notifyWatchers)
        : base(processingThreads, liveCalls, notifyWatchers)
    {
        this.textingAgent = textingAgent;
        this.memory       = memory;
        this.context      = context;
        this.engram       = engram;
        this.customAgents = customAgents;
        this.graphFor     = graphFor;
        this.pipelineById = pipelineById;

        textingAgent.ThreadBufferFull     += key => ThreadBufferFull?.Invoke(key);
        textingAgent.ThreadBecameInactive += key => ThreadBecameInactive?.Invoke(key);
    }

    internal string[]? PortsOf(string agent)
    {
        if (PipelineGraph.BuiltInPorts.TryGetValue(agent, out string[]? ports))
        {
            if (agent.Equals("Memory", StringComparison.OrdinalIgnoreCase) && memory is null)
                return null;
            // Each token beyond its fixed ports becomes an input.
            if (agent.Equals("Dialogue", StringComparison.OrdinalIgnoreCase))
                return ports.Concat(PipelineGraph.PromptTokens(textingAgent.AgentPrompt).Where(t => !dialogueOwnTokens.Contains(t, StringComparer.OrdinalIgnoreCase))).ToArray();
            return ports;
        }
        return customAgents.TryGetValue(agent, out CustomAgent? c) ? PipelineGraph.PromptTokens(c.AgentPrompt + "\n" + c.MessagePrompt).ToArray() : null;
    }

    protected override LiveCallInfo BuildLiveCall(string threadKey) =>
        new("Dialogue", threadKey, 0, textingAgent.BudgetResponse, textingAgent.BudgetContext, textingAgent.BudgetImage);

    protected override async Task<string> RunAsync(
        Thread               thread,
        string               threadKey,
        string               effectivePrompt,
        string               username,
        string?              platformContext,
        Func<string, Task>?  onDelta,
        CancellationTokenSource cts,
        string?              localPath,
        Func<string, Task>?  onTextDelta = null)
    {
        PipelineGraph graph = graphFor(thread.GraphId);

        Shared.Logger.LogInformation("[Graph:{Graph}] ({Thread}) prompt\n\"{Prompt}\"", graph.Name, threadKey, effectivePrompt);

        string? contextSummary = context?.GetContext(threadKey);
        PrivacyMode privacy    = thread.IsGuarded ? PrivacyMode.Guarded : PrivacyMode.Unrestricted;
        string historyText     = FormatHistory(thread.GetChatHistory());

        double? recallSeconds = null;

        string? top = await RunGraph(graph, historyText, effectivePrompt, isTop: true, depth: 0);
        return top ?? "";

        async Task<string?> RunGraph(PipelineGraph graph, string history, string message, bool isTop, int depth)
        {
            if (depth > MAX_DEPTH)
                throw new InvalidOperationException($"Sub-pipelines are nested more than {MAX_DEPTH} deep.");

            // Null is a real value: the agent had nothing to say.
            ConcurrentDictionary<string, string?> outputs = new();
            foreach (PipelineGraph.Node start in graph.Nodes.Where(n => n.Type == PipelineGraph.NodeType.Start))
            {
                outputs[$"{start.Id}:{PipelineGraph.START_HISTORY}"] = history;
                outputs[$"{start.Id}:{PipelineGraph.StartMessage}"] = message;
            }

            string feederId = graph.Edges.First(e => graph.Nodes.First(n => n.Id == e.To).Type == PipelineGraph.NodeType.End && !graph.IsPathway(e)).From;
            string? result = null;

            // A reviewer doesn't run as a step: it reviews the reply as it is written.
            HashSet<string> reviewers = isTop
                ? graph.Nodes.Where(n => n.Type == PipelineGraph.NodeType.Agent && n.Agent is { } a && customAgents.TryGetValue(a, out CustomAgent? ca) && ca.Pathways is { Count: > 0 }
                                         && graph.Edges.Any(e => e.From == feederId && e.To == n.Id)).Select(n => n.Id).ToHashSet()
                : new();
            ConcurrentDictionary<string, double> took = new();

            foreach (List<PipelineGraph.Node> wave in graph.Order()!)
            {
                wave.RemoveAll(n => reviewers.Contains(n.Id));
                if (wave.Count == 0)
                    continue;
                string?[] results = await Task.WhenAll(wave.Select(node => RunNode(node)));
                for (int i = 0; i < wave.Count; i++)
                {
                    if (wave[i].Id == feederId)
                        result = results[i];
                    outputs[wave[i].Id] = results[i];
                }
            }
            return result;

            // So one failed node doesn't take the whole reply down.
            async Task<string?> RunNode(PipelineGraph.Node node)
            {
                Stopwatch nodeSw = Stopwatch.StartNew();
                try { return await RunNodeCore(node); }
                catch (Exception ex) when (node.OnError is not null && !cts.IsCancellationRequested)
                {
                    Shared.Logger.LogWarning(ex, "[Graph:{Graph}] ({Thread}) {Node} failed — carrying on with its fallback text. {Error}", graph.Name, threadKey, node.Agent ?? node.Pipeline ?? node.Id, ex.Message);
                    return node.OnError;
                }
                finally { took[node.Id] = nodeSw.Elapsed.TotalSeconds; }
            }

            async Task<string?> RunNodeCore(PipelineGraph.Node node)
            {
                Dictionary<string, string?> inputs = new(StringComparer.OrdinalIgnoreCase);
                foreach (PipelineGraph.Edge e in graph.Edges.Where(e => e.To == node.Id))
                    inputs[e.Port] = outputs.TryGetValue(OutputKey(graph, e), out string? v) ? v : null;
                bool isReply = isTop && node.Id == feederId;

                if (node.Type == PipelineGraph.NodeType.Pipeline)
                {
                    PipelineGraph sub = pipelineById(node.Pipeline!) ?? throw new InvalidOperationException($"Pipeline '{node.Pipeline}' no longer exists.");
                    Stopwatch subSw = Stopwatch.StartNew();
                    string? subResult = await RunGraph(sub, inputs.GetValueOrDefault(PipelineGraph.START_HISTORY) ?? history, inputs.GetValueOrDefault(PipelineGraph.StartMessage) ?? message, isTop: false, depth + 1);
                    Shared.Logger.LogInformation("[Graph:{Graph}] ({Thread}) sub-pipeline '{Sub}' finished in {Sec:F1}s.", graph.Name, threadKey, sub.Name, subSw.Elapsed.TotalSeconds);
                    return subResult;
                }

                string agentName = node.Agent!;
                Stopwatch sw = Stopwatch.StartNew();

                string? threadCode = node.ThreadCode, quickMessage = null;
                NoteLines? lines = null;
                HashSet<(int, int)>? shownBefore = null;
                if (agentName.Equals("Memory", StringComparison.OrdinalIgnoreCase))
                {
                    thread.MemoryDeltaThisTurn = false;
                    if (!customAgents.TryGetValue(SystemAgents.Walker, out CustomAgent? walker))
                        return await Recall();
                    if (memory is null || !thread.HasMemoryAccess)
                        return null;
                    threadCode ??= RECALL_CODE;
                    Thread recall = thread.GetOrCreateChild(threadCode, walker.Name, () => NewOwnThread(thread, threadCode, walker));
                    if (AnswersWithLines(thread))
                    {
                        lines = recall.Lines ??= new NoteLines();
                        lines.WindowAt(recall.ContextStart);
                        shownBefore = lines.Snapshot();
                        thread.MemoryDeltaThisTurn = thread.MemoryBlockStart >= 0 && thread.MemoryBlockStart == thread.ContextStart;
                        quickMessage = new MemoryApi(memory, thread, contextSummary, privacy).QuickMessage(VoiceNotes.Strip(message), SinceText(thread.GetChatHistory(), recall), lines);
                    }
                    StartingPoints start = new MemoryApi(memory, thread, contextSummary, privacy).Start(message, recall);
                    if (start.Text is null)
                        return null;
                    inputs["starting"] = start.Text;
                    inputs["audience"] = start.Audience;
                    // Everything since the window last moved is still in view, so only what's new is asked for.
                    thread.MemoryDeltaThisTurn = thread.MemoryBlockStart >= 0 && thread.MemoryBlockStart == thread.ContextStart;
                    inputs["task"] = (start.UnreadLeads.Count > 0 ? SystemAgents.WalkerUnreadHint(start.UnreadLeads) : "")
                                     + (thread.MemoryDeltaThisTurn ? SystemAgents.WALKER_DELTA_TASK : SystemAgents.WALKER_FULL_TASK);
                    agentName  = SystemAgents.Walker;
                }

                if (agentName.Equals("Dialogue", StringComparison.OrdinalIgnoreCase))
                {
                    inputs.TryGetValue("memories", out string? mem);
                    Dictionary<string, string> dialogueTokens = inputs.ToDictionary(kv => kv.Key, kv => kv.Value ?? "", StringComparer.OrdinalIgnoreCase);
                    dialogueTokens["memory"] = dialogueTokens["memories"] = mem?.Trim() ?? "";
                    // An unwired input reads as empty, not as the literal token.
                    foreach (string extra in PortsOf("Dialogue") ?? [])
                        dialogueTokens.TryAdd(extra, "");
                    bool placesMemory = System.Text.RegularExpressions.Regex.IsMatch(textingAgent.AgentPrompt, @"\{(memory|memories)\}");
                    Agent.PromptTokens.Value = dialogueTokens;
                    if (isReply)
                        ReviewLoop.Active.Value = LoopFor(node, textingAgent);
                    try
                    {
                        return await textingAgent.Prompt(thread, effectivePrompt, new PromptOptions
                        {
                            Username            = username,
                            RecallNotes         = mem,
                            MemoryInPrompt      = placesMemory,
                            RecallSeconds       = recallSeconds,
                            ContextSummary      = contextSummary,
                            Ct                  = cts.Token,
                            UserMessagePreadded = true,
                            OnDelta             = onDelta,
                            OnTextDelta         = onTextDelta,
                        });
                    }
                    finally
                    {
                        Agent.PromptTokens.Value = null;
                        ReviewLoop.Active.Value = null;
                    }
                }

                CustomAgent agent = customAgents[agentName];

                // An agent behind a step with nothing to hand over is skipped.
                if (!isReply && inputs.Values.Any(v => v is null))
                {
                    Shared.Logger.LogInformation("[Graph:{Graph}] ({Thread}) {Agent} skipped: an input was empty.", graph.Name, threadKey, agentName);
                    return null;
                }
                inputs["message"] = message;
                Dictionary<string, string> filled = inputs.ToDictionary(kv => kv.Key, kv => kv.Value ?? "", StringComparer.OrdinalIgnoreCase);

                // Found again by its code on the next message.
                Thread? own = null;
                if (!isReply && threadCode is { } code)
                {
                    own = thread.GetOrCreateChild(code, agentName, () => NewOwnThread(thread, code, agent));
                    await own.RunLock.WaitAsync(cts.Token);
                }
                string result;
                try
                {
                    int checkpoint = own?.History.Count ?? 0;
                    List<ThreadMessage> chat = thread.GetChatHistory();
                    filled["since"] = own is null ? history : SinceText(chat, own);
                    using IDisposable _ = CustomAgent.Resolve(quickMessage is not null ? SystemAgents.QUICK_RECALL_PROMPT : PipelineGraph.Fill(agent.AgentPrompt, filled));
                    string userText = quickMessage ?? (string.IsNullOrWhiteSpace(agent.MessagePrompt) ? message : PipelineGraph.Fill(agent.MessagePrompt, filled));
                    if (quickMessage is null && agentName == SystemAgents.Walker && inputs.GetValueOrDefault("task") is { } task)
                        userText = WithTask(agent, userText, task);
                    if (isReply)
                    {
                        // The user's own message is already in the thread.
                        ReviewLoop.Active.Value = LoopFor(node, agent);
                        try
                        {
                            result = await agent.Prompt(thread, message, new PromptOptions
                            {
                                Username = username, ContextSummary = contextSummary, Ct = cts.Token, UserMessagePreadded = true, OnDelta = onDelta,
                            });
                        }
                        finally { ReviewLoop.Active.Value = null; }
                    }
                    else
                    {
                        if (agentName == SystemAgents.Walker)
                            agent.OnStepCompletePipeline ??= AskToWriteUp;
                        int maxTokens = agentName == SystemAgents.Walker ? RECALL_MAX_TOKENS : 0;
                        try
                        {
                            result = await agent.Prompt(own ?? NewScratch(agent), userText, new PromptOptions { Username = username, Ct = cts.Token, MaxTokensOverride = maxTokens });
                        }
                        catch
                        {
                            if (own is not null && own.History.Count > checkpoint)
                                own.History.RemoveRange(checkpoint, own.History.Count - checkpoint);
                            if (shownBefore is not null)
                                lines?.Restore(shownBefore);
                            throw;
                        }
                        // The chat's display markers must not reach the next agent.
                        result = System.Text.RegularExpressions.Regex.Replace(result, @"<!--ari-[^>]*-->", "").Trim();
                        if (agentName == SystemAgents.Walker)
                            result = WithoutEcho(result, username);
                        if (lines is not null && quickMessage is not null)
                        {
                            string answer = result;
                            // What she was really sent, so a turn they cut short doesn't count as told.
                            List<string> sent = thread.MemoryDeltaThisTurn
                                ? thread.History.Skip(thread.ContextStart).OfType<Prompt>().Select(p => p.SentText ?? "").Where(t => t.Length > 0).ToList() : [];
                            result = lines.Expand(answer, line => sent.Any(t => t.Contains(line, StringComparison.Ordinal)))
                                     ?? (thread.MemoryDeltaThisTurn ? Agent.NOTHING_NEW : Agent.NOTHING_YET);
                            Shared.Logger.LogInformation("[Recall] ({Thread}) chose {Answer} → {Chars} characters of notes.", threadKey, answer.ReplaceLineEndings(" "), result.Length);
                        }
                        // Recall copies an empty answer left in its thread next time, even with the right note open, so none is kept.
                        bool forgettable = agentName == SystemAgents.Walker && own is not null && Agent.FoundNothing(result);
                        if (forgettable)
                        {
                            own!.History.RemoveRange(checkpoint, own.History.Count - checkpoint);
                            if (shownBefore is not null)
                                lines?.Restore(shownBefore);
                        }
                        else if (own is not null)
                            own.LastChatCount = chat.Count;
                    }
                }
                finally { own?.RunLock.Release(); }
                Shared.Logger.LogInformation("[Graph:{Graph}] ({Thread}) {Agent} finished in {Sec:F1}s.", graph.Name, threadKey, agentName, sw.Elapsed.TotalSeconds);
                return result;

                ReviewLoop? LoopFor(PipelineGraph.Node writerNode, Agent writer)
                {
                    PipelineGraph.Node? rev = graph.Nodes.FirstOrDefault(n => reviewers.Contains(n.Id));
                    if (rev is null || !customAgents.TryGetValue(rev.Agent!, out CustomAgent? reviewer))
                        return null;
                    PipelineGraph.Edge? back = graph.Edges.FirstOrDefault(e => e.From == rev.Id && graph.IsPathway(e) && e.To == writerNode.Id);
                    string replyPort = graph.Edges.First(e => e.From == writerNode.Id && e.To == rev.Id).Port;
                    ReviewLoop loop = new()
                    {
                        Chat = thread, Reviewer = reviewer, Writer = writer, ReviewerReplyPort = replyPort, Message = message,
                        LoopPathway = back?.FromPort, CritiquePort = back?.Port ?? "critique", MaxRounds = back?.MaxRounds ?? 2,
                        UserSentAt = thread.History.OfType<Prompt>().LastOrDefault()?.Timestamp ?? DateTime.Now,
                        ReviewerInputs = () => graph.Edges.Where(e => e.To == rev.Id && e.From != writerNode.Id)
                            .ToDictionary(e => e.Port, e => outputs.TryGetValue(OutputKey(graph, e), out string? v) ? v ?? "" : "", StringComparer.OrdinalIgnoreCase),
                    };
                    foreach (PipelineGraph.Node done in graph.Nodes.Where(n => took.ContainsKey(n.Id) && n.Id != writerNode.Id))
                        loop.Steps.Add(new ReviewLoop.Step(pipLabel(done), "done", took[done.Id]));
                    loop.Steps.Add(new ReviewLoop.Step(writer is Dialogue ? "Dialogue" : writer.Name, "wrote the reply", 0, ReviewLoop.StepKind.Write));
                    return loop;
                }

                // A failed recall never blocks the reply.
                async Task<string?> Recall()
                {
                    if (memory is null || !thread.HasMemoryAccess)
                        return null;
                    Stopwatch recallSw = Stopwatch.StartNew();
                    try
                    {
                        string? notes = await memory.GetNotes(thread.GetChatHistory(), message, contextSummary, cts.Token, privacy);
                        recallSeconds = recallSw.Elapsed.TotalSeconds;
                        return notes;
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        Shared.Logger.LogWarning(ex, "[Memory] ({Thread}) Memory recall failed — continuing without memories. {Error}", threadKey, ex.Message);
                        recallSeconds = recallSw.Elapsed.TotalSeconds;
                        return PipelineGraph.MEMORY_UNAVAILABLE_TEXT;
                    }
                }
            }
        }
    }

    private static string pipLabel(PipelineGraph.Node n) => n.Agent is "Memory" ? "Recall" : n.Agent ?? n.Pipeline ?? n.Id;

    /// ##########################
    ///     Recall
    /// ##########################
    // Off, spoken turns use the same Recall as typed ones: slower, and it writes the memories up itself.
    internal static bool QuickRecall { get; set; } = true;

    // Only where the whole note may be quoted: a guarded conversation needs its answer worded with care.
    private static bool AnswersWithLines(Thread thread) => QuickRecall && thread.Pipeline is ThreadPipeline.Speech && !thread.IsGuarded;

    // Messages saved before {task} existed end without it.
    private static string WithTask(CustomAgent walker, string userText, string task)
    {
        if (walker.MessagePrompt?.Contains("{task}") == true)
            return userText;
        return userText.Contains(SystemAgents.WALKER_FULL_TASK)
            ? userText.Replace(SystemAgents.WALKER_FULL_TASK, task)
            : $"{userText}\n\n{task}";
    }

    // Recall sometimes copies a speaker tag from the history.
    private static string WithoutEcho(string block, string username)
    {
        string speakers = $"ARI|{System.Text.RegularExpressions.Regex.Escape(username)}";
        return System.Text.RegularExpressions.Regex.Replace(block, $@"^\s*(?:{speakers})\s*:\s*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    // Not the already-open reminders.
    private static List<string> OpenedNotes(IEnumerable<ThreadItem> items)
    {
        List<string> titles = new();
        foreach (Response response in items.OfType<Response>())
            foreach (TraceStep step in response.Trace?.ToList() ?? [])
                if (step is { Kind: TraceKind.ToolResult, Name: "recall_memory" } && step.Text?.StartsWith("# ") == true)
                    titles.Add(step.Text[2..].Split('\n')[0].Trim());
        return titles.Distinct().ToList();
    }

    private static string? AskToWriteUp(Thread recall, string stepText, bool hadTools)
    {
        if (!Agent.IsNothingNew(stepText) || recall.streamingResponse is not { } turn || recall.WriteUpAsked == turn)
            return null;
        List<string> opened = OpenedNotes([turn]);
        if (opened.Count == 0)
            return null;
        recall.WriteUpAsked = turn;
        return SystemAgents.WalkerWriteUp(opened);
    }

    // So the first conversation doesn't wait for it.
    internal async Task WarmRecallAsync(string username)
    {
        if (memory is null || !customAgents.TryGetValue(SystemAgents.Walker, out CustomAgent? walker))
            return;
        Thread chat = new(ThreadPipeline.Dialogue, "warmup-recall") { Internal = true, HasMemoryAccess = true };
        chat.History.Add(new Prompt { AuthorName = username, Text = ".", Timestamp = DateTime.Now });
        Thread recall = chat.GetOrCreateChild(RECALL_CODE, walker.Name, () => NewOwnThread(chat, RECALL_CODE, walker));
        StartingPoints start = new MemoryApi(memory, chat, null, PrivacyMode.Unrestricted).Start(".", recall);
        Dictionary<string, string> filled = new(StringComparer.OrdinalIgnoreCase)
        {
            ["audience"] = start.Audience, ["since"] = $"{username}: .", ["starting"] = start.Text ?? "", ["task"] = SystemAgents.WALKER_FULL_TASK, ["message"] = ".",
        };
        using IDisposable _ = CustomAgent.Resolve(PipelineGraph.Fill(walker.AgentPrompt, filled));
        await walker.Prompt(recall, PipelineGraph.Fill(walker.MessagePrompt ?? "", filled), new PromptOptions { Username = username, WarmOnly = true });
    }

    /// <summary>Puts the notes Recall opens in every conversation (ARI's own and the speaker's) in front of it before the first words, so that turn doesn't wait for them.</summary>
    internal async Task PrepareRecallAsync(Thread thread, string username, CancellationToken ct = default)
    {
        if (memory is null || !thread.HasMemoryAccess || !customAgents.TryGetValue(SystemAgents.Walker, out CustomAgent? walker))
            return;
        Thread recall = thread.GetOrCreateChild(RECALL_CODE, walker.Name, () => NewOwnThread(thread, RECALL_CODE, walker));
        // Held throughout, so a first message sent early waits for this rather than reading the same notes again beside it.
        await recall.RunLock.WaitAsync(ct);
        try
        {
            if (recall.History.Count > 0 || recall.OpenNotes is not null)
                return;
            List<Note> notes = new[] { "ARI", username }
                .Where(n => !string.IsNullOrEmpty(n)).Select(n => Brain.GetNote(n!)).OfType<Note>()
                .Where(n => !(thread.IsGuarded && n.Path.StartsWith("Private/", StringComparison.OrdinalIgnoreCase)))
                .DistinctBy(n => n.Path).ToList();
            if (notes.Count == 0)
                return;
            Dictionary<string, string> filled = new(StringComparer.OrdinalIgnoreCase) { ["audience"] = "", ["since"] = "", ["starting"] = "", ["task"] = "", ["message"] = "" };
            bool quick = AnswersWithLines(thread);
            if (quick)
                recall.Lines ??= new NoteLines();
            using IDisposable _ = CustomAgent.Resolve(quick ? SystemAgents.QUICK_RECALL_PROMPT : PipelineGraph.Fill(walker.AgentPrompt, filled));
            // In its opening context rather than as a message, where the "already open" check looks and nothing later rewrites it.
            recall.OpenNotes = "NOTES ALREADY OPEN\n\n" + string.Join("\n\n", notes.Select(n => recall.Lines?.ShowAll(n) ?? $"# {n.Title}\n\n{n.SensitivityNotice}{n.Content}"));
            recall.Lines?.Pin();
            await walker.Prompt(recall, ".", new PromptOptions { Username = username, Ct = ct, WarmOnly = true });
        }
        finally
        {
            // The warming message was never part of the conversation.
            if (recall.OpenNotes is not null && recall.LastChatCount == 0)
                recall.History.Clear();
            recall.RunLock.Release();
        }
    }

    private static Thread NewScratch(CustomAgent agent)
    {
        Thread scratch = new(ThreadPipeline.Dialogue, $"graph:{Guid.NewGuid():N}") { Internal = true, ReadOnlyTools = true };
        EquipThread(scratch, agent);
        return scratch;
    }

    // Internal, so it is off the chat list and Engram leaves it alone.
    private static Thread NewOwnThread(Thread parent, string code, CustomAgent agent)
    {
        Thread child = new(ThreadPipeline.Dialogue, $"{parent.Key}:{code}")
        {
            Internal = true, ReadOnlyTools = true, KeepToolHistory = true, KeepToolResults = true, Parent = parent, Code = code, OwnerAgent = agent.Name, Label = $"{agent.Name} ({code})",
        };
        EquipThread(child, agent);
        return child;
    }

    private static void EquipThread(Thread thread, CustomAgent agent)
    {
        // Recall only remembers. Able to load more, it went and did the user's task itself, and each load re-read its whole context.
        if (agent.Name != SystemAgents.Walker)
        {
            new ListTools(thread).Register(thread);
            new RequestTools(thread).Register(thread);
        }
        foreach (string group in agent.PreloadedTools ?? [])
            ToolFactories.LoadGroup(group, thread);
    }

    private const int FIRST_LOOK = 12;

    private static string SinceText(List<ThreadMessage> chat, Thread sub)
    {
        IEnumerable<ThreadMessage> fresh = sub.History.Count == 0 || sub.LastChatCount > chat.Count ? chat.TakeLast(FIRST_LOOK) : chat.Skip(sub.LastChatCount);
        return string.Join("\n", fresh.Select(m => $"{m.Username}: {m.Content}"));
    }

    private string OutputKey(PipelineGraph graph, PipelineGraph.Edge e)
    {
        PipelineGraph.Node? source = graph.Nodes.FirstOrDefault(n => n.Id == e.From);
        if (source?.Type == PipelineGraph.NodeType.Start)
            return $"{e.From}:{e.FromPort.ToLowerInvariant()}";
        return e.From;
    }

    private static string FormatHistory(List<ThreadMessage> history)
    {
        StringBuilder sb = new();
        foreach (ThreadMessage m in history)
            sb.Append(m.Username).Append(": ").AppendLine(m.Content);
        return sb.ToString().TrimEnd();
    }
    /// ##########################
}
