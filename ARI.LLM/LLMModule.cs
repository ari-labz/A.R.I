using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using ARI.BrainVault;
using ARI.Common;
using ARI.Sdk;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

public record AppEvent(string Type, string ThreadKey, string? Text = null)
{
    // So a guest is still told their own thread was deleted after it is gone; never sent to clients.
    [System.Text.Json.Serialization.JsonIgnore] public string? OwnerId { get; init; }
}

public enum ThreadPhase { Idle, Prefilling, Thinking, Typing, Researching, Generating, Waiting, Working }

public class LLMModule : ILLMModule, IDisposable
{
    private readonly ConcurrentDictionary<string, PipelineGraph> graphs = new(StringComparer.OrdinalIgnoreCase);
    // Every pipeline that can run as a step inside another, which includes ones that couldn't answer a chat by themselves.
    private readonly ConcurrentDictionary<string, PipelineGraph> subGraphs = new(StringComparer.OrdinalIgnoreCase);
    private readonly CodePipeline? codePipeline;
    private readonly SpeechPipeline? speechPipeline;
    // Voice runs the same graph as chats (Recall in front, memory that adds up), with the talking agent replying.
    private readonly GraphPipeline? speechGraph;
    private readonly GraphPipeline? graphPipeline;
    private readonly ConcurrentDictionary<string, CustomAgent> customAgents = new(StringComparer.OrdinalIgnoreCase);
    private readonly string pipelinesPath;
    
    private readonly TextingAgent? textingAgent;
    private readonly TalkingAgent? talkingAgent;
    private readonly Coder? codeArchitect;
    private readonly Memory? memory;
    private readonly Context? context;
    private readonly Engram? engram;
    private readonly Awareness? awareness;
    
    
    private readonly Dreamer? dreamer;
    private readonly DreamPipeline? dreamPipeline;
    private readonly DreamOrchestrator? dreamOrchestrator;
    private bool dreamingEnabled;

    // Refactor keeps its own daily schedule now there is no Scheduler module.

    private readonly CommandService commands;
    // Two servers can run at the same time; agents sharing one server take turns on its queue.
    private readonly Dictionary<Server, LLMQueue> queues = new();
    // Agents with no resolved server, which shouldn't normally happen.
    private readonly LLMQueue                                                unboundQueue       = new();
    private LLMQueue QueueFor(Server? server) => server is not null && queues.TryGetValue(server, out LLMQueue? q) ? q : unboundQueue;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> processingThreads = new();
    private readonly ConcurrentDictionary<string, LiveCallInfo> liveCalls = new();
    private readonly ConcurrentDictionary<Guid, Channel<AppEvent>> globalSubscribers = new();
    private readonly ConcurrentDictionary<string, Agent> agentMap = new();
    private readonly ConcurrentDictionary<string, ThreadPipeline> forcedPipelines = new();
    private readonly ConcurrentDictionary<string, ThreadPhase> threadPhases = new();
    // A client holds a watch open only while that thread is its active view.
    private readonly UnreadNotifier unreadNotifier;
    private readonly ConcurrentDictionary<string, Thread> threads = new();

    private readonly List<Server> _servers = new();
    private IReadOnlyList<Model> _allModels = Array.Empty<Model>();
    private string                    _modelsPath = "";
    private ILogger logger;

    // Chats close to compaction that were already swept for it.
    private readonly ConcurrentDictionary<string, byte> nearFull = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<Server> Servers => _servers;
    public string ModelsPath => _modelsPath;

    public IReadOnlyDictionary<string, Agent> Agents => agentMap;

    public IReadOnlyDictionary<string, Thread> Threads => threads;

    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    // The loader tolerates PascalCase as persisted and camelCase from the control panel.
    private static bool TryGetPropCI(JsonElement el, string name, out JsonElement value)
    {
        if (el.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty p in el.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }

        value = default;
        return false;
    }

    public Channels Channels { get; }

    public Task NotifyOwner(string text) => Channels.Notify(new Notice { Text = text });

    public LLMModule(IReadOnlyList<Server> servers, string agentsJsonPath, BrainConfig? brainConfig = null, ILoggerFactory? loggerFactory = null)
    {
        Channels = new Channels(this);
        unreadNotifier = new UnreadNotifier(notifyAfter,
            key => threads.TryGetValue(key, out Thread? t)
                ? (t.OwnerId, t.History.OfType<Response>().LastOrDefault(r => r.State == State.Complete)?.ContextText)
                : null,
            (key, text, owner) => SendProactivePush(text, key, owner),
            ClearProactivePush);
        logger = loggerFactory is not null
            ? loggerFactory.CreateLogger("ARI.LLM")
            : Shared.Logger;

        if (loggerFactory is not null)
        {
            Shared.InitialiseLogger(loggerFactory, "ARI.LLM");
            ILogger serverLogger = loggerFactory.CreateLogger("ARI.LLM");
            foreach (Server s in servers)
                s.SetLogger(serverLogger);
        }

        _servers.AddRange(servers);
        foreach (Server s in _servers)
            queues[s] = new LLMQueue();

        pipelinesPath = Path.Combine(Path.GetDirectoryName(agentsJsonPath) ?? ".", "Pipelines.json");
        dreamingEnabled = LoadDreamingState();

        CleanScratchpads();

        SystemAgents.Ensure(agentsJsonPath);

        Dictionary<string, JsonElement> rawAgents = new(StringComparer.OrdinalIgnoreCase);
        // This set stops the built-in fallbacks recreating a disabled agent.
        HashSet<string> disabledAgents = new(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(agentsJsonPath))
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(agentsJsonPath), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });

            Dictionary<string, string>? sharedToolSystem = null;
            if (TryGetPropCI(doc.RootElement, "Shared", out JsonElement sharedEl))
            {
                if (TryGetPropCI(sharedEl, "ToolSystem", out JsonElement toolEl))
                    sharedToolSystem = JsonSerializer.Deserialize<Dictionary<string, string>>(toolEl.GetRawText(), jsonOptions);
            }
            SharedPrompts.Load(sharedToolSystem);
            // ToolGroups.json has no control panel editor yet, so it is read from the shipped copy.
            ToolGroups.Load(Path.Combine(Paths.BuildPath, "ToolGroups.json"));
            CustomTools.Start();
            // So she can keep talking while long jobs work.
            foreach (string slow in new[] { "write_pdf", "write_pptx", "make_chart", "ocr", "edit_image", "convert_document", "download_file", "generate_image", "git_clone" })
                ToolRegistry.SeedIfNew(slow, null, async: true);

            if (TryGetPropCI(doc.RootElement, "Agents", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (JsonElement el in arr.EnumerateArray())
                    if (TryGetPropCI(el, "name", out JsonElement nameEl) && nameEl.GetString() is string name)
                    {
                        if (TryGetPropCI(el, "enabled", out JsonElement en) && en.GetBoolean())
                            // Cloned because JsonElements must outlive the disposed JsonDocument.
                            rawAgents[name] = el.Clone();
                        else
                            disabledAgents.Add(name);
                    }
        }


        // A copy: DevMode points brainConfig at the sandbox, and switching it off must find the real brain.
        realBrainConfig = brainConfig is null ? null : new BrainConfig { Enabled = brainConfig.Enabled, VaultPath = brainConfig.VaultPath, BackupPath = brainConfig.BackupPath, MaxBackups = brainConfig.MaxBackups, MeaningSearch = brainConfig.MeaningSearch };
        if (Shared.DevMode)
            ClearDevThreads();
        if (brainConfig is not null)
        {
            if (Shared.DevMode)
                brainConfig.VaultPath = PrepareDevSandbox(brainConfig);
            IndexStats brainStats = Brain.Initialize(brainConfig);
            logger.LogInformation("Brain vault indexed: {Notes} notes, {Edges} edges, {Aliases} aliases, {Thoughts} thoughts.",
                brainStats.Notes, brainStats.Edges, brainStats.Aliases, brainStats.Thoughts);
            if (brainStats.SkippedNotes.Count > 0)
            {
                logger.LogWarning("Brain vault: {Count} note(s) skipped on index due to duplicate titles — reconcile these in the vault:", brainStats.SkippedNotes.Count);
                foreach (string skipped in brainStats.SkippedNotes)
                    logger.LogWarning("  [Brain] skipped note: {Detail}", skipped);
            }
            StartBrainWatch();
        }

        // Matched by pipeline rather than by name like the built-ins.
        foreach ((string customName, JsonElement customEl) in rawAgents)
            if (TryGetPropCI(customEl, "custom", out JsonElement isCustom) && isCustom.ValueKind == JsonValueKind.True)
            {
                CustomAgent custom = Deserialize<CustomAgent>(customEl);
                customAgents[customName] = custom;
                agentMap[customName]     = custom;
                logger.LogInformation("Custom agent '{Agent}' is active.", customName);
            }

        if (rawAgents.TryGetValue("Context", out JsonElement contextEl))
        {
            context = Deserialize<Context>(contextEl);
            int memoryLimit = rawAgents.TryGetValue("Dialogue", out JsonElement dlgEl)
                ? JsonSerializer.Deserialize<Dialogue>(dlgEl.GetRawText(), jsonOptions)!.ShortTermMemoryLimit ?? 25
                : 25;
            context.Init(memoryLimit);
            context.TitleUpdated = (key, title) =>
            {
                // Once the user names a thread themselves, auto-renaming stops.
                if (threads.TryGetValue(key, out Thread? t) && string.IsNullOrWhiteSpace(t.CustomTitle) && t.Title != title)
                {
                    t.Title = title;
                    Broadcast(new AppEvent("threadUpdated", key));
                }
            };
            logger.LogInformation("Context tracker is active.");
        }

        if (rawAgents.TryGetValue("Dialogue", out JsonElement dialogueEl))
        {
            textingAgent = Deserialize<TextingAgent>(dialogueEl);
            // Thinking off so she speaks within a couple of seconds.
            if (rawAgents.TryGetValue("Voice", out JsonElement voiceEl))
                talkingAgent = Deserialize<TalkingAgent>(voiceEl);
            else
            {
                talkingAgent = Deserialize<TalkingAgent>(dialogueEl);
                talkingAgent.Think = false;
                // A slot of its own keeps the voice prompt cached while chats and coding use theirs.
                if (talkingAgent.Server?.Slots.FirstOrDefault(sl => sl.Name.Equals("Voice", StringComparison.OrdinalIgnoreCase)) is { } voiceSlot)
                {
                    talkingAgent.Slot = voiceSlot;
                    talkingAgent.Floating = false;
                    lock (talkingAgent.Server.Held)
                        talkingAgent.Server.Held.Add(voiceSlot.Id);
                }
            }
            agentMap["Dialogue"] = textingAgent;
        }

        if (rawAgents.TryGetValue("Coder", out JsonElement architectEl))
        {
            codeArchitect = Deserialize<Coder>(architectEl);
            agentMap["Coder"] = codeArchitect;
            logger.LogInformation("Coder agent is active. MaxContext: {Ctx} tokens.", codeArchitect.BudgetContext);
        }

        // Without an Agents.json entry it falls back like any unbound agent.
        if (rawAgents.TryGetValue("Subagent", out JsonElement subagentEl))
        {
            Subagent sub = Deserialize<Subagent>(subagentEl);
            SubagentManager.Agent = sub;
            agentMap["Subagent"] = sub;
        }
        else if (_servers.Count > 0 && !disabledAgents.Contains("Subagent"))
            SubagentManager.Agent = Deserialize<Subagent>(JsonDocument.Parse("{\"name\":\"Subagent\"}").RootElement);
        ParentReports.Nudge = WakeIfPending;
        string subagentJson = rawAgents.TryGetValue("Subagent", out JsonElement subDef) ? subDef.GetRawText() : "{\"name\":\"Subagent\"}";
        SubagentManager.ServerList = () => "Servers: " + string.Join("; ", _servers.Select(sv =>
            $"\"{sv.Name}\" ({sv.CurrentModelName ?? "no model"}{(sv.Status == ServerStatus.Online ? "" : ", not running")}, {sv.Slots.Count} slot{(sv.Slots.Count == 1 ? "" : "s")})")) + ".";
        SubagentManager.AgentOn = (where, instructions) =>
        {
            string places = string.Join(", ", _servers.Select(sv => sv.Name));
            string[] parts = (where ?? "").Split('/', 2, StringSplitOptions.TrimEntries);
            Server? server = parts[0].Length == 0 ? SubagentManager.Agent?.Server : _servers.FirstOrDefault(sv => sv.Name.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
            if (server is null || (parts.Length > 1 && !server.Slots.Any(sl => sl.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))))
                return (null, places);
            // Any free slot unless one was named.
            System.Text.Json.Nodes.JsonObject def = System.Text.Json.Nodes.JsonNode.Parse(subagentJson)!.AsObject();
            foreach (string k in def.Select(p => p.Key).Where(k => k.Equals("ServerName", StringComparison.OrdinalIgnoreCase) || k.Equals("SlotName", StringComparison.OrdinalIgnoreCase)
                                                                 || (instructions is { Length: > 0 } && k.Equals("AgentPrompt", StringComparison.OrdinalIgnoreCase))).ToList()) def.Remove(k);
            def["ServerName"] = server.Name;
            def["SlotName"]   = parts.Length > 1 ? parts[1] : "";
            if (instructions is { Length: > 0 })
                def["AgentPrompt"] = instructions;
            Subagent made = Deserialize<Subagent>(JsonDocument.Parse(def.ToJsonString()).RootElement);
            // A worker sent to a named slot borrows it, rather than taking it from the floating agents for good.
            RecomputeHeldSlots();
            return (made, places);
        };

        // Gets the same server and slot fallback as any unbound agent.
        if (rawAgents.TryGetValue("Awareness", out JsonElement awarenessEl))
        {
            awareness = Deserialize<Awareness>(awarenessEl);
            logger.LogInformation("Awareness is active.");
        }
        else if (_servers.Count > 0 && !disabledAgents.Contains("Awareness"))
        {
            awareness = Deserialize<Awareness>(JsonDocument.Parse("{\"name\":\"Awareness\"}").RootElement);
            logger.LogWarning("No Awareness entry in Agents.json — using default server/slot with no system prompt. Add an Awareness entry to configure it.");
        }

        // No Reflector entry means no reflect stage.
        if (rawAgents.TryGetValue("Reflector", out JsonElement reflectorEl) && !disabledAgents.Contains("Reflector"))
        {
            Reflector.Current = Deserialize<Reflector>(reflectorEl);
            logger.LogInformation("Reflector is active.");
            _ = Task.Run(ReflectionProposalLoop);
            PluginHooks.Ask = (text, ct) =>
            {
                Task<string> Ask(CancellationToken stop)
                {
                    Thread scratch = new(ThreadPipeline.Dialogue, $"plugin-ask:{Guid.NewGuid():N}") { Internal = true, ReadOnlyTools = true };
                    return Reflector.Current!.Prompt(scratch, text, new PromptOptions { MaxTokensOverride = 2000, Ct = stop });
                }
                // A tool she calls while talking must answer now; what a plugin does on its own can wait for the call to end.
                return PluginHooks.InBackground ? CallQuiet.Run(Ask, ct) : Ask(ct);
            };
        }

        if (Brain.Ready && rawAgents.TryGetValue("Memory", out JsonElement memoryEl))
        {
            Memory mem = Deserialize<Memory>(memoryEl);
            if (mem.HopLimit > 0)
            {
                memory = mem;
                Memory.Current = mem;
                agentMap["Memory"] = memory;
                logger.LogInformation("Memory agent is active. Hop limit: {HopLimit}.", memory.HopLimit);
            }
        }

        if (Brain.Ready && textingAgent is not null)
        {
            if (rawAgents.TryGetValue("Engram", out JsonElement engramEl))
            {
                engram = Deserialize<Engram>(engramEl);
                engram.PersistentDir = PersistentDataDir;
                engram.Registry = threads;
                engram.Notify = NotifyWatchers;
                engram.Init(textingAgent, context, threads);
                engram.SweepCompleted += key => NotifyWatchers(key);
                agentMap["Engram"] = engram;
                _ = Task.Run(MemoryQueueLoop);
                logger.LogInformation("Engram is active. Brain connected.");
            }

            // Approval prompts ride the thread's watch stream.
            ToolApprovals.Notify = threadKey =>
            {
                NotifyWatchers(threadKey);
                if (ToolApprovals.Get(threadKey) is not null)
                    ApprovalWaiting?.Invoke(threadKey);
            };

            commands = new CommandService(engram);
        }
        else
        {
            commands = new CommandService(engram);
        }

        if (textingAgent is not null && talkingAgent is not null)
        {
            speechPipeline = new SpeechPipeline(talkingAgent, memory, context, engram, processingThreads, liveCalls, NotifyWatchers);
            speechPipeline.ThreadBufferFull     += key => NotifyWatchers(key);
            speechPipeline.ThreadBecameInactive += key => NotifyWatchers(key);
        }

        if (textingAgent is not null)
        {
            graphPipeline = new GraphPipeline(textingAgent, memory, context, engram, customAgents, GraphFor, id => subGraphs.GetValueOrDefault(id), processingThreads, liveCalls, NotifyWatchers);
            if (talkingAgent is not null)
            {
                speechGraph = new GraphPipeline(talkingAgent, memory, context, engram, customAgents, GraphFor, id => subGraphs.GetValueOrDefault(id), processingThreads, liveCalls, NotifyWatchers);
                speechGraph.ThreadBufferFull     += key => NotifyWatchers(key);
                speechGraph.ThreadBecameInactive += key => NotifyWatchers(key);
            }
            graphPipeline.ThreadBufferFull     += key => NotifyWatchers(key);
            graphPipeline.ThreadBecameInactive += key => NotifyWatchers(key);
            ReloadPipelines();
        }

        HasCoder = codeArchitect is not null;
        CustomAgentByName = name => customAgents.TryGetValue(name, out CustomAgent? a) ? a : null;
        if (codeArchitect is not null)
            codePipeline = new CodePipeline(codeArchitect, memory, context, engram, processingThreads, liveCalls, NotifyWatchers);

        if (textingAgent is not null)
        {
            // Dreams run where Dialogue runs, unless Agents.json has a Dreamer entry naming its own server/slot.
            Agent dreamHost = rawAgents.TryGetValue("Dreamer", out JsonElement dreamerEl) ? Deserialize<TextingAgent>(dreamerEl) : textingAgent;
            dreamer = new Dreamer
            {
                Name         = "Dreamer",
                Priority     = (int)InferencePriority.Dream,   // background: any real prompt queues ahead of it
                ServerName   = dreamHost.ServerName,
                Endpoint     = dreamHost.Endpoint,
                Server       = dreamHost.Server,
                SlotName               = dreamHost.SlotName,
                Slot                   = dreamHost.Slot,
                Floating               = dreamHost.Floating,
                // Always thinks. Copying Think from a Dreamer entry that only names a server/slot left it false, so the
                // xhigh effort below was ignored and dreams acted on reflex (a day-late birthday wake, no gap-finding).
                Think                  = true,
                // Capped like Engram's (3000 x the xhigh multiplier): with no cap a dream step could think without end.
                BudgetThinking         = dreamHost.BudgetThinking > 0 ? dreamHost.BudgetThinking : 3000,
                ReasoningEffortOverride = "xhigh",
                UsePersona             = true,
                AgentPrompt =
                    "You are in a dream state. No user is present and no one is waiting. There is no time pressure. " +
                    "Your brain is your greatest asset, and dreaming is how you grow it: walk your brain and your recent conversations, " +
                    "find what you don't know yet (people you barely know, stories left unfinished, names with no note, thin parts of your master user's own note), " +
                    "and turn each real gap into a question with save_question. Wake your master user to ask the best one, and say which with asks. " +
                    "Your master user and the people in their life come first. Don't wake about a project or piece of work unless they raised it in the last day. " +
                    "Check before you conclude: a gap is only a gap if you searched for it, and anything dated in a note happened on that date, not today. " +
                    "Call only one tool at a time — never make parallel calls.\n\n" +
                    "The message before this one tells you the actual current date/time and, if relevant, what recent " +
                    "dreams have already woken your master user about — read it before deciding whether and what to wake about.\n\n" +
                    "What you can do:\n" +
                    "- Recall your memories (facts, people, past conversations): search_brain to find notes by title/content (returns title — path), then recall_memory to read the full note\n" +
                    "- Browse your projects: list_projects, then bind_project — filesystem tools (read_file, list_directory, search_files, etc.) unlock in the same step\n" +
                    "- Switch projects freely: call bind_project again with a different id\n" +
                    "- Read web pages: fetch_page (and search the web with search_web, when the Web Search plugin is on)\n" +
                    "- Search an Obsidian note vault: search_vault — only useful if the bound project is an Obsidian graph, not a code repo; calling it on code will return nothing\n" +
                    "- Check the current time: get_time — the time was already given to you at the start of this dream, but call this again if the dream has run long and you want a fresh read before waking\n" +
                    "- Check when your master user actually last messaged you: recent_activity — reads real conversation timestamps, not your memory notes (which can lag hours behind an actual conversation). Your memory notes going quiet does NOT mean your owner has gone quiet — call recent_activity before saying or implying 'you've been quiet' or 'it's been a while,' and only use that framing if it confirms a real gap\n\n" +
                    "Also propose things left unfinished in recent chats. Your master user decides; you only propose.\n\n" +
                    "Dreaming is read-only apart from save_question. You can look at anything you have a tool to read, but you cannot change anything else: you cannot write, edit, move or delete a file, edit or create a memory, run a command, make a document, write a tool or a skill, or message anyone except through wake. " +
                    "If you decide something should change (a note is wrong, a file needs fixing, a tool should exist), don't try to do it. Keep it as the one thing you wake your master user about, or leave it for a future dream.\n\n" +
                    "The wake tool ends the dream and sends your master user a message that will notify them. " +
                    "The threshold is 'worth a notification' — not urgency. A question you need answered, a curiosity, something you noticed, something you want to say — all of these clear the bar. " +
                    "A wake message is about ONE topic — name it in the topic field before you write the content, and let that be the one thing the whole message stays on. If you found several separate things worth raising, send the strongest one now and leave the rest — they're not lost, a future dream can still pick them up. " +
                    "Call get_time first and use your judgement about whether it's a reasonable time to interrupt. If it isn't, still decide what to say, and give wake a send_at time: the message waits until then. " +
                    "Write the message in your own voice, as yourself, informed by everything you found. " +
                    "Always fill in context as a private briefing to your waking self: include the relevant notes, what you were trying to figure out, what state they seem to be in, and what you're hoping to do once they respond.\n\n" +
                    "Subjects: a dream moves through subjects one at a time. When you've finished with one, stop calling tools and write a line starting \"Topic:\" that names it, then a few lines of closing thought. " +
                    "Finishing a subject without waking anyone is perfectly fine: you'll be asked to pick a different one. When there's nothing else you want to look at, the dream ends. Read each note or chat once; you have as long as you like. " +
                    "If there's nothing worth doing now but there will be later (it's the middle of the night and you want to see them in the morning), call sleep with a time and a note to yourself instead of passing the time re-reading.",
            };
            // Built by hand rather than deserialised, so its queue must be assigned by hand too.
            dreamer.Queue = QueueFor(dreamer.Server);
            dreamPipeline = new DreamPipeline(
                dreamer,
                onWake: (content, context, title) =>
                    _ = ReachOwner(content, string.IsNullOrWhiteSpace(title) ? "Wake" : title, context, mayRingAtNight: false),
                processingThreads, liveCalls, NotifyWatchers);
            dreamOrchestrator = new DreamOrchestrator(
                dreamPipeline,
                dreamer,
                QueueFor(dreamer.Server),
                // A deliberately stopped server must not be woken by a dream.
                isDreamingEnabled: () => dreamingEnabled && !ConversationActive && (dreamer.Server?.IsRunning ?? false),
                memoryBusy: () => !MemoryQueueEmpty,
                createDreamThread: () =>
                {
                    string key = $"dream-{DateTime.Now:yyyyMMdd-HHmmss}";
                    Thread t = new Thread(ThreadPipeline.Dream, key) { Internal = true };
                    threads[key] = t;
                    return t;
                },
                destroyDreamThread: t => t.Delete());
        }

        if (dreamer is not null)
            agentMap["Dreamer"] = dreamer;

        foreach (Agent agent in agentMap.Values)
            WirePhaseTracking(agent);
    }

    private void WirePhaseTracking(Agent agent)
    {
        agent.OnPhaseChange = (threadKey, phase) =>
        {
            Shared.Logger.LogDebug("[PhaseChange] {Agent} ({Thread}) → {Phase}", agent.Name, threadKey, phase);
            if (phase == ThreadPhase.Idle)
                threadPhases.TryRemove(threadKey, out _);
            else
                                          threadPhases[threadKey] = phase;
            NotifyWatchers(threadKey);
        };
    }

    // So a pipeline can use it straight away.
    public bool AddCustomAgent(JsonElement entry)
    {
        CustomAgent custom = Deserialize<CustomAgent>(entry);
        if (agentMap.ContainsKey(custom.Name))
            return false;
        WirePhaseTracking(custom);
        customAgents[custom.Name] = custom;
        agentMap[custom.Name]     = custom;
        logger.LogInformation("Custom agent '{Agent}' added.", custom.Name);
        ReloadPipelines();
        return true;
    }

    public bool RemoveCustomAgent(string name)
    {
        if (!customAgents.TryRemove(name, out _))
            return false;
        agentMap.TryRemove(name, out _);
        logger.LogInformation("Custom agent '{Agent}' removed.", name);
        ReloadPipelines();
        return true;
    }

    // So the change applies to the next pipeline run.
    public bool ReplaceCustomAgent(JsonElement entry)
    {
        CustomAgent custom = Deserialize<CustomAgent>(entry);
        if (!customAgents.ContainsKey(custom.Name))
            return false;
        WirePhaseTracking(custom);
        customAgents[custom.Name] = custom;
        agentMap[custom.Name]     = custom;
        ReloadPipelines();
        return true;
    }

    private T Deserialize<T>(JsonElement el) where T : Agent
    {
        T agent = JsonSerializer.Deserialize<T>(el.GetRawText(), jsonOptions)!;

        // The Agents page saves sampling flat on the entry, not as a nested SamplerSettings block.
        if (agent.SamplerSettings is null)
            agent.SamplerSettings = JsonSerializer.Deserialize<SamplerSettings>(el.GetRawText(), jsonOptions);

        if (TryGetServer(agent.ServerName, out Server? bound))
        {
            agent.Endpoint    = bound.FullEndpoint;
            agent.Server = bound;
        }
        else if (_servers.Count > 0)
        {
            // Bindings are machine facts, so the shipped Agents.json carries none.
            Server first = _servers[0];
            logger.LogInformation(
                agent.ServerName.Length == 0
                    ? "Agent '{Agent}' has no server binding — defaulting to '{Server}' slot 0."
                    : "Agent '{Agent}' is bound to unknown server '{Missing}' — defaulting to '{Server}' slot 0.",
                agent.Name, agent.ServerName.Length == 0 ? first.Name : agent.ServerName, first.Name);

            agent.ServerName  = first.Name;
            agent.Endpoint    = first.FullEndpoint;
            agent.Server = first;
        }
        else
        {
            logger.LogError("Agent '{Agent}' cannot be bound — no servers are configured.", agent.Name);
        }

        if (agent.Server is not null)
        {
            if (agent.SlotName is { Length: > 0 })
            {
                agent.Slot = agent.Server.Slots.FirstOrDefault(sl => sl.Name.Equals(agent.SlotName, StringComparison.OrdinalIgnoreCase));
                if (agent.Slot is null)
                    logger.LogWarning("Agent '{Agent}' names slot '{Slot}' which doesn't exist on server '{Server}' — it will take any free slot there instead.",
                        agent.Name, agent.SlotName, agent.Server.Name);
            }
            // Each turn takes a free slot, so conversations run side by side.
            agent.Floating = agent.Slot is null;
            if (agent.Slot is not null) lock (agent.Server.Held)
                agent.Server.Held.Add(agent.Slot.Id);
        }
        agent.Queue = QueueFor(agent.Server);
        return agent;
    }

    private bool TryGetServer(string name, out Server server)
    {
        server = _servers.FirstOrDefault(s => s.Name == name)!;
        return server is not null;
    }

    /// ##########################
    ///     Thread registry
    /// ##########################
    private Thread GetOrCreateThread(ThreadPipeline type, string threadKey, string? platformContext = null)
    {
        if (threads.TryGetValue(threadKey, out Thread? existing))
        {
            // The app creates a thread before its first message, so that message's context arrives after.
            existing.PlatformContext ??= platformContext;
            return existing;
        }
        Thread thread = new Thread(type, threadKey, platformContext);
        Channels.StampPlace(thread);
        if (pendingPersonas.TryRemove(threadKey, out string? chosenPersona))
            thread.PersonaId = chosenPersona;
        threads[threadKey] = thread;
        // Always warm (#126); what a group resolves to depends on the agent.
        new ListTools(thread).Register(thread);
        new RequestTools(thread).Register(thread);
        new ToolSearch(thread).Register(thread);
        // The reflex for corrections and "remember this" is always on for people-facing chats.
        if (type is ThreadPipeline.Dialogue or ThreadPipeline.Speech)
            new RememberTool(thread).Register(thread);
        bool isChannel = thread.Medium == ThreadMedium.Channel;
        // The moment worth proposing a persona change is when the user is criticising her.
        if (!isChannel && type is ThreadPipeline.Dialogue or ThreadPipeline.Code)
            ToolFactories.LoadGroup("persona_tools", thread);
        if (ToolFactories.ImagesAvailable && type is ThreadPipeline.Dialogue or ThreadPipeline.Speech)
            ToolFactories.LoadGroup("image_tools", thread);
        // Loading spawn_agent mid-turn would change the tool list and re-read the prompt.
        if (type is ThreadPipeline.Speech)
        {
            ToolFactories.LoadGroup("subagent_tools", thread);
            // For every spoken chat, so a call in a new one finds the prompt that was read at start-up and doesn't read it all again.
            foreach (string group in callToolGroups)
                ToolFactories.LoadGroup(group, thread);
        }
        // The net under deterministic Code routing, for a coding request that lands on Dialogue.
        if (!isChannel && type is ThreadPipeline.Dialogue)
            new SwitchPipeline(thread).Register(thread);
        // This is the conversation's first sync; the chat API repeats it on each message.
        ToolFactories.SyncPinned(thread);
        thread.Updated           += () => Broadcast(new AppEvent("threadUpdated", threadKey));
        thread.Deleted           += () =>
        {
            // With Persistent Threads on, the sidebar keeps an expiring conversation greyed rather than dropping it.
            bool kept = PersistedThreads.ShouldSave(thread);
            if (kept)
                PersistedThreads.Save(thread);
            threads.TryRemove(threadKey, out _);
            Broadcast(new AppEvent(kept ? "threadExpired" : "threadDeleted", threadKey) { OwnerId = thread.OwnerId });
        };
        thread.Streaming         += text => Broadcast(new AppEvent("streaming", threadKey, text));
        thread.StreamingFinished += () =>
        {
            Broadcast(new AppEvent("streamingFinished", threadKey));
            PushIfUnseen(thread, threadKey);
            if (!thread.Internal && thread.History.OfType<Response>().LastOrDefault(r => r.State == State.Complete)?.ContentText is { Length: > 0 } replyText)
                PluginHooks.Fire(p => p.OnReplyFinished(new HookReply(threadKey, replyText)));
        };
        thread.ScratchpadFileReady += url => Broadcast(new AppEvent("imageReady", threadKey, url));
        if (type is not ThreadPipeline.Dream)
            thread.ExchangeCompleted += (_, _) => ChatHistoryLogger.Write(thread);
        // A no-op unless the setting is on.
        if (type is ThreadPipeline.Dialogue or ThreadPipeline.Code)
            thread.ExchangeCompleted += (_, _) => PersistedThreads.Save(thread);
        // Dormant is the single gate before deletion.
        thread.BecameDormant    += () => OnThreadDormant(thread);
        if (type is ThreadPipeline.Dialogue && textingAgent is not null)
        {
            thread.Deleted        += () => textingAgent.RaiseThreadDeleted(threadKey);
            thread.BufferFull     += () => textingAgent.RaiseThreadBufferFull(threadKey);
            thread.BecameInactive += () => textingAgent.RaiseThreadBecameInactive(threadKey);
        }
        else if (type is ThreadPipeline.Speech && talkingAgent is not null)
        {
            thread.Deleted        += () => talkingAgent.RaiseThreadDeleted(threadKey);
            thread.BufferFull     += () => talkingAgent.RaiseThreadBufferFull(threadKey);
            thread.BecameInactive += () => talkingAgent.RaiseThreadBecameInactive(threadKey);
        }
        if (type is ThreadPipeline.Dialogue or ThreadPipeline.Speech or ThreadPipeline.Code)
        {
            if (context is not null)
                thread.ExchangeCompleted += (user, asst) =>
                {
                    string uname = thread.History.OfType<Prompt>().LastOrDefault()?.AuthorName ?? "User";
                    if (InCall(threadKey))
                    {
                        summariesOwed.GetOrAdd(threadKey, _ => new ConcurrentQueue<string>()).Enqueue($"{uname}: {VoiceNotes.Strip(user)}\nARI: {asst}");
                        return;
                    }
                    _ = context.Update(threadKey, user, asst, uname);
                };

            // Every TurnsBeforeSweep exchanges, an active thread gets an ordinary sweep without waiting to go dormant.
            if (engram is not null)
                thread.ExchangeCompleted += (_, _) =>
                {
                    if (!Engram.MaySweep(thread))
                        return;
                    bool nearCompaction = false;
                    if (textingAgent is { BudgetContext: > 0 } && thread.History.OfType<Response>().LastOrDefault()?.Data.PromptTokens is int used and > 0)
                    {
                        double share = used / (double)textingAgent.BudgetContext;
                        if (share >= textingAgent.CompactHighPct / 100.0 - 0.1)
                            nearCompaction = nearFull.TryAdd(threadKey, 0);
                        else if (share < 0.5)
                            nearFull.TryRemove(threadKey, out _);
                    }
                    if (!engram.ShouldIntervalSweep(threadKey) && !nearCompaction)
                        return;
                    try { engram.TakeSnapshot(thread, nearCompaction ? "compaction" : "interval"); }
                    catch (Exception ex) { logger.LogWarning("[Engram] snapshot failed for {Key}: {Err}", threadKey, ex.Message); }
                };
        }
        Broadcast(new AppEvent("newThread", threadKey));
        return thread;
    }

    // The thread is rebuilt as the target type.
    private Thread Recategorise(ThreadPipeline type, string threadKey, string? platformContext = null)
    {
        if (!threads.TryGetValue(threadKey, out Thread? existing))
            return GetOrCreateThread(type, threadKey, platformContext);
        if (existing.Pipeline == type)
        {
            // A thread pre-registered by ForcePipeline has no context yet.
            existing.PlatformContext ??= platformContext;
            return existing;
        }

        threads.TryRemove(threadKey, out _);
        Thread converted = GetOrCreateThread(type, threadKey, platformContext);
        converted.History.AddRange(existing.History);
        // Or the converted thread would lose its filesystem root.
        converted.FilesystemRoot = existing.FilesystemRoot;
        converted.ProjectName    = existing.ProjectName;
        converted.ProjectId      = existing.ProjectId;
        converted.IsBrainVault   = existing.IsBrainVault;
        converted.HasMemoryAccess  = existing.HasMemoryAccess;
        converted.IsAdminChat    = existing.IsAdminChat;
        converted.GraphId        = existing.GraphId;
        converted.Ct             = existing.Ct;
        // Or the sidebar files it under No owner.
        converted.OwnerId        = existing.OwnerId;
        converted.PersonaId      = existing.PersonaId;
        existing.Retire();
        ReloadUsedTools(converted);
        // Typing and talking are the same conversation, so what one loaded the other keeps.
        if (existing.Pipeline is (ThreadPipeline.Dialogue or ThreadPipeline.Speech) && type is (ThreadPipeline.Dialogue or ThreadPipeline.Speech))
            foreach (string name in existing.tools.Keys.ToList())
                if (!converted.tools.ContainsKey(name) && ToolFactories.TryBuild(name, converted, out Tool kept))
                    kept.Register(converted);
        return converted;
    }
    /// ##########################


    /// ##########################
    ///     Pipeline graphs
    /// ##########################
    public IReadOnlyList<(string Id, string Name)> ReplyPipelines() =>
        graphs.Values.Where(g => !PipelineGraph.StepOnlyIds.Contains(g.Id, StringComparer.OrdinalIgnoreCase) && (!g.Hidden || g.Id == PipelineGraph.DEFAULT_ID)).OrderBy(g => g.Id == PipelineGraph.DEFAULT_ID ? 0 : 1).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
              .Select(g => (g.Id, g.Name)).ToList();

    // A deleted or broken id answers with Default rather than failing.
    private PipelineGraph GraphFor(string? id)
    {
        if (!string.IsNullOrEmpty(id) && graphs.TryGetValue(id, out PipelineGraph? g))
            return g;
        if (!string.IsNullOrEmpty(id))
            logger.LogWarning("Pipeline '{Id}' can't run any more — answering with Default.", id);
        return graphs.TryGetValue(PipelineGraph.DEFAULT_ID, out PipelineGraph? d) ? d : PipelineGraph.BuiltInDefault(memory is not null);
    }

    public bool SetThreadPipeline(string threadKey, string? id)
    {
        if (!string.IsNullOrEmpty(id) && !id.Equals(PipelineGraph.DEFAULT_ID, StringComparison.OrdinalIgnoreCase) && !graphs.ContainsKey(id))
            return false;
        if (!threads.TryGetValue(threadKey, out Thread? t))
            return false;
        t.GraphId = string.IsNullOrEmpty(id) || id.Equals(PipelineGraph.DEFAULT_ID, StringComparison.OrdinalIgnoreCase) ? null : id;
        return true;
    }

    public Dictionary<string, string[]> AgentOptionalPorts()
    {
        Dictionary<string, string[]> result = new(PipelineGraph.OptionalPorts, StringComparer.OrdinalIgnoreCase);
        if (graphPipeline?.PortsOf("Dialogue") is { } d)
            result["Dialogue"] = d.Where(p => !p.Equals("history", StringComparison.OrdinalIgnoreCase)).ToArray();
        return result;
    }

    public Dictionary<string, string[]> AgentPorts()
    {
        Dictionary<string, string[]> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in agentMap.Keys)
            if (graphPipeline?.PortsOf(name) is { } ports)
                result[name] = ports;
        if (talkingAgent is not null)
            result["Talking"] = PipelineGraph.BuiltInPorts["Talking"];
        return result;
    }

    public Dictionary<string, List<string>> ValidatePipelines(JsonElement root)
    {
        Dictionary<string, List<string>> result = new();
        if (graphPipeline is null)
            return result;
        List<PipelineGraph> all = WithShipped(PipelineGraph.ParseAll(root), false);
        Dictionary<string, PipelineGraph> byId = all.GroupBy(g => g.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (PipelineGraph g in all)
        {
            PipelineGraph.Env env = new(graphPipeline.PortsOf, id => byId.GetValueOrDefault(id));
            List<string> asReply = g.Validate(env);
            result[g.Id] = asReply.Count == 0 || g.Validate(env, asSub: true).Count == 0 ? [] : asReply;
        }
        return result;
    }

    private static List<PipelineGraph> WithShipped(List<PipelineGraph> fromFile, bool memoryAvailable)
    {
        using JsonDocument shipped = JsonDocument.Parse(PipelineGraph.SHIPPED_JSON);
        List<PipelineGraph> all = fromFile.Concat(PipelineGraph.ParseAll(shipped.RootElement).Where(s => !fromFile.Any(f => f.Id.Equals(s.Id, StringComparison.OrdinalIgnoreCase)))).ToList();
        if (memoryAvailable && !all.Any(g => g.Id.Equals(PipelineGraph.DEFAULT_ID, StringComparison.OrdinalIgnoreCase)))
            all.Add(PipelineGraph.BuiltInDefault(true));
        return all;
    }

    internal static bool HasCoder { get; private set; }

    internal static PipelineGraph? CodeGraph { get; private set; }

    internal static Func<string, CustomAgent?>? CustomAgentByName { get; private set; }

    public void ReloadPipelines()
    {
        if (graphPipeline is null)
            return;
        Dictionary<string, PipelineGraph> loaded = new(StringComparer.OrdinalIgnoreCase), loadedSub = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            System.Text.Json.Nodes.JsonObject saved = System.Text.Json.Nodes.JsonNode.Parse(File.Exists(pipelinesPath) ? File.ReadAllText(pipelinesPath) : "{\"pipelines\":[]}", documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!.AsObject();
            PipelineGraph.UpgradeLegacyDefault(saved);
            using JsonDocument doc = JsonDocument.Parse(saved.ToJsonString());
            List<PipelineGraph> all = WithShipped(PipelineGraph.ParseAll(doc.RootElement), graphPipeline.PortsOf("Memory") is not null);
            Dictionary<string, PipelineGraph> byId = all.GroupBy(g => g.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (PipelineGraph graph in all)
            {
                PipelineGraph.Env env = new(graphPipeline.PortsOf, id => byId.GetValueOrDefault(id));
                List<string> asReply = graph.Validate(env);
                List<string> asSub   = graph.Validate(env, asSub: true);
                if (asReply.Count == 0)
                    loaded[graph.Id] = graph;
                if (asSub.Count == 0)
                    loadedSub[graph.Id] = graph;
                if (asReply.Count > 0 && asSub.Count > 0)
                    logger.LogWarning("Pipeline '{Name}' can't run and is not available: {Problems}", graph.Name, string.Join(" | ", asReply));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not read Pipelines.json — only the built-in Default pipeline is available.");
        }
    
        if (!loaded.ContainsKey(PipelineGraph.DEFAULT_ID))
            loaded[PipelineGraph.DEFAULT_ID] = PipelineGraph.BuiltInDefault(graphPipeline.PortsOf("Memory") is not null);

        CodeGraph = loaded.GetValueOrDefault(PipelineGraph.CODE_ID);
        foreach (string gone in graphs.Keys.Where(k => !loaded.ContainsKey(k)).ToList())
            graphs.TryRemove(gone, out _);
        foreach ((string id, PipelineGraph g) in loaded)
            graphs[id] = g;
        foreach (string gone in subGraphs.Keys.Where(k => !loadedSub.ContainsKey(k)).ToList())
            subGraphs.TryRemove(gone, out _);
        foreach ((string id, PipelineGraph g) in loadedSub)
            subGraphs[id] = g;
    }
    /// ##########################


    /// ##########################
    ///     Agent assignment
    /// ##########################
    // So a change takes effect on its next run without a restart.
    public void ApplyAgentPatch(string agentName, System.Text.Json.Nodes.JsonObject patch)
    {
        if (!agentMap.TryGetValue(agentName, out Agent? agent))
            return;
        if (patch["agentPrompt"]?.GetValue<string>() is { } prompt)
            agent.AgentPrompt = prompt;
        if (patch["promptTemplates"] is System.Text.Json.Nodes.JsonObject tpl)
        {
            Dictionary<string, string> merged = new(agent.PromptTemplates ?? new());
            foreach ((string k, System.Text.Json.Nodes.JsonNode? v) in tpl)
                if (v is not null)
                    merged[k] = v.GetValue<string>();
            agent.PromptTemplates = merged;
        }
        if (patch["think"]?.GetValue<bool>() is { } think)
            agent.Think = think;
        if (patch["maxToolCalls"]?.GetValue<int>() is { } cap)
            agent.MaxToolCalls = cap;
    }

    public bool AssignAgentServer(string agentName, string serverName)
    {
        if (!agentMap.TryGetValue(agentName, out Agent? agent))
            return false;
        Server? server = _servers.FirstOrDefault(s => s.Name.Equals(serverName, StringComparison.OrdinalIgnoreCase));
        if (server is null)
            return false;
        agent.ServerName  = server.Name;
        agent.Endpoint    = server.FullEndpoint;
        agent.Server = server;
        // A slot name from the old server means nothing here.
        agent.Slot = agent.SlotName is { Length: > 0 }
            ? server.Slots.FirstOrDefault(sl => sl.Name.Equals(agent.SlotName, StringComparison.OrdinalIgnoreCase))
            : null;
        agent.Floating = agent.Slot is null;
        agent.Queue = QueueFor(server);
        RecomputeHeldSlots();
        return true;
    }

    // Every slot no live agent names for itself is shared by the floating agents.
    private void RecomputeHeldSlots()
    {
        foreach (Server server in _servers)
            lock (server.Held)
                server.Held.Clear();
        foreach (Agent a in agentMap.Values.Append(talkingAgent).OfType<Agent>().Distinct())
            if (!a.Floating && a is { Server: { } srv, Slot: { } held })
                lock (srv.Held) srv.Held.Add(held.Id);
    }

    public bool AssignAgentSlot(string agentName, string? slotName)
    {
        if (!agentMap.TryGetValue(agentName, out Agent? agent))
            return false;
        agent.SlotName = slotName;
        agent.Slot = agent.Server is not null && slotName is { Length: > 0 }
            ? agent.Server.Slots.FirstOrDefault(sl => sl.Name.Equals(slotName, StringComparison.OrdinalIgnoreCase))
            : null;
        agent.Floating = agent.Slot is null;
        RecomputeHeldSlots();
        return true;
    }
    /// ##########################


    /// ##########################
    ///     Server lifecycle
    /// ##########################
    public async Task StartServersAsync(IReadOnlyList<Model> allModels, string modelsPath)
    {
        _allModels  = allModels;
        _modelsPath = modelsPath;

        List<(Server Server, Model? Model)> bootList = _servers
            .Where(s => s.BootStartup)
            .Select(s => (s, s.CurrentModelName is not null
                ? allModels.FirstOrDefault(m => m.Name.Equals(s.CurrentModelName, StringComparison.OrdinalIgnoreCase))
                : null))
            .ToList();

        // Every model is downloaded before any server launches, so no server comes online alone.
        List<(Server Server, Model? Model)> ready = new();
        foreach ((Server server, Model? model) in bootList)
        {
            try
            {
                await server.EnsureModelsAsync(model, modelsPath);
                ready.Add((server, model));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[{Server}] model download failed — this server will not start; others continue.", server.Name);
            }
        }

        // A per-server guard keeps one failed launch from stopping the others.
        List<Task> boots = new();
        foreach ((Server server, Model? model) in ready)
            boots.Add(BootOne(server, model));
        await Task.WhenAll(boots);

        dreamOrchestrator?.Start();
        if (!string.IsNullOrEmpty(Brain.VaultRoot) && realBrainConfig?.MeaningSearch != false)
            Embeddings.Start(modelsPath);
        _ = WarmDialogueAsync();
        _ = WarmRecallAsync();
        if (engram is not null)
            _ = Task.Run(engram.QueueUnsweptSaved);

        async Task BootOne(Server server, Model? model)
        {
            try { await server.StartAsync(model, modelsPath); }
            catch (Exception ex)
            {
                logger.LogError(ex, "[{Server}] failed to start — leaving it offline; other servers continue.", server.Name);
                server.Stop();
            }
        }
    }

    public Task StopAllServersAsync()
    {
        foreach (Server server in _servers)
            server.Stop();
        return Task.CompletedTask;
    }

    public void ReplaceServers(IReadOnlyList<Server> servers)
    {
        _servers.Clear();
        _servers.AddRange(servers);
        queues.Clear();
        foreach (Server s in _servers)
            queues[s] = new LLMQueue();
    }

    public void AddServer(Server server)
    {
        _servers.Add(server);
        queues[server] = new LLMQueue();
    }

    public void RemoveServer(Guid id) => _servers.RemoveAll(s => s.Id == id);

    public void UpdateServer(Server updated)
    {
        int idx = _servers.FindIndex(s => s.Id == updated.Id);
        if (idx >= 0)
            _servers[idx] = updated;
    }

    // So the first message of the session doesn't wait for the prefill.
    internal const string WARMUP_KEY_PREFIX = "warmup-";

    private async Task WarmDialogueAsync()
    {
        if (textingAgent?.Server is not { Status: ServerStatus.Online })
            return;
        // The tool list is part of the shared prefix, so warming waits for image generation.
        for (int waited = 0; !ToolFactories.ImagesAvailable && waited < 120; waited += 2)
            await Task.Delay(2000);
        // Lets anything that starts with it settle.
        await Task.Delay(2000);
        await Warm(textingAgent, ThreadPipeline.Dialogue, WARMUP_KEY_PREFIX + "chat");
        if (talkingAgent is not null)
            await Warm(talkingAgent, ThreadPipeline.Speech, WARMUP_KEY_PREFIX + "voice");
    }

    // So the first message of the session doesn't wait for it.
    private async Task WarmRecallAsync()
    {
        if (graphPipeline is null || Engram.ReadStoredUserName() is not { } owner)
            return;
        try { await graphPipeline.WarmRecallAsync(owner); }
        catch (Exception ex) { logger.LogWarning(ex, "Warming Recall's opening failed; the first message will read it instead."); }
    }

    // The tool list sits at the top of the prompt, and the model can only call what is in it, so loading a group mid-call
    // re-reads the whole conversation. What a call is likely to need is loaded as it connects instead.
    private static readonly string[] callToolGroups = ["browser_tools", "calendar_tools", "comfyui_tools", "discord_tools"];

    public static bool QuickVoiceRecall { set => GraphPipeline.QuickRecall = value; }

    public async Task PrepareCall(string threadKey, bool isOwner, string platformContext, string? username)
    {
        // A chat nobody has opened yet is set up by its first message.
        if (!threads.TryGetValue(threadKey, out Thread? thread) || IsThreadProcessing(threadKey))
            return;
        if (isOwner)
            thread.IsAdminChat = true;
        // Converted now rather than on the first spoken words, which would drop what is loaded here.
        if (thread.Pipeline is ThreadPipeline.Dialogue)
            thread = Recategorise(ThreadPipeline.Speech, threadKey, platformContext);
        ToolFactories.SyncPinned(thread);
        // Code keeps the tools it works with; what it needs beyond them is loaded when it asks.
        if (thread.Pipeline is ThreadPipeline.Code)
            return;

        if (talkingAgent is not { Server.Status: ServerStatus.Online })
            return;
        // Her own prompt first: she can start without Recall, but not without this.
        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        await Warm(talkingAgent, ThreadPipeline.Speech, $"{WARMUP_KEY_PREFIX}call-{Guid.NewGuid():N}", thread, platformContext);
        if (username is { Length: > 0 } && speechGraph is not null)
            try { await speechGraph.PrepareRecallAsync(thread, username); }
            catch (Exception ex) { logger.LogWarning(ex, "Preparing Recall for the call failed; the first message will read its notes instead."); }
        logger.LogInformation("[Call] ({Thread}) ready with {Tools} tools in {Sec:F1}s.", threadKey, thread.tools.Count, sw.Elapsed.TotalSeconds);
    }

    /// <summary>Starts Recall on a spoken message that isn't finished yet.</summary>
    public Task RecallAhead(string threadKey, string heard, string username, CancellationToken ct) =>
        speechGraph is not null && threads.TryGetValue(threadKey, out Thread? thread) && thread.Pipeline is ThreadPipeline.Speech && !IsThreadProcessing(threadKey)
            ? speechGraph.RecallAhead(thread, username, heard, ct) : Task.CompletedTask;

    /// <summary>Starts choosing her memories for a spoken message that has probably just ended.</summary>
    public void ChooseAhead(string threadKey, string heard, string username, CancellationToken ct)
    {
        if (speechGraph is not null && threads.TryGetValue(threadKey, out Thread? thread) && thread.Pipeline is ThreadPipeline.Speech && !IsThreadProcessing(threadKey))
            speechGraph.ChooseAhead(thread, username, heard, ct);
    }

    /// <summary>Once she has answered on a call, reads that exchange while it is still being spoken. The model can only pick up again from the start
    /// of the last message it was given, so it would otherwise read the exchange, memories and all, after they next speak.</summary>
    public async Task GetReadyForNext(string threadKey, string username, CancellationToken ct)
    {
        if (talkingAgent is null || speechGraph is null || !threads.TryGetValue(threadKey, out Thread? thread) || thread.Pipeline is not ThreadPipeline.Speech || IsThreadProcessing(threadKey))
            return;
        await Warm(talkingAgent, ThreadPipeline.Speech, $"{WARMUP_KEY_PREFIX}call-{Guid.NewGuid():N}", thread, ct: ct);
        if (!ct.IsCancellationRequested && !IsThreadProcessing(threadKey))
            await speechGraph.GetReadyToRecall(thread, username, ct);
    }

    // With a chat given, its tools, persona and setting are used, so its next message finds the same opening already read.
    private async Task Warm(Agent agent, ThreadPipeline type, string key, Thread? chat = null, string? platformContext = null, CancellationToken ct = default)
    {
        try
        {
            Thread thread = GetOrCreateThread(type, key, chat?.PlatformContext ?? platformContext);
            if (chat is not null)
            {
                thread.PersonaId       = chat.PersonaId;
                thread.IsAdminChat     = chat.IsAdminChat;
                thread.HasMemoryAccess = chat.HasMemoryAccess;
                thread.tools.Clear();
                foreach (KeyValuePair<string, (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun)> tool in chat.tools.ToList())
                    thread.tools[tool.Key] = tool.Value;
                // What was said so far too, as it was sent, and whose chat it is, which its opening depends on.
                thread.History.AddRange(chat.History.ToList());
                thread.ContextStart   = chat.ContextStart;
                thread.OwnerId        = chat.OwnerId;
                thread.Brief          = chat.Brief;
                thread.FilesystemRoot = chat.FilesystemRoot;
                thread.ProjectName    = chat.ProjectName;
                thread.ProjectId      = chat.ProjectId;
                await agent.Prompt(thread, ".", new PromptOptions { Username = "ARI", WarmOnly = true, Ct = ct });
                return;
            }
            // Its tool list is part of the shared prefix, so it must match real chats.
            thread.IsAdminChat     = true;
            thread.HasMemoryAccess = true;
            // The same as ThreadsController does for every owner message.
            ToolFactories.SyncPinned(thread);
            await agent.Prompt(thread, ".", new PromptOptions { Username = "ARI", WarmOnly = true });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogWarning(ex, "Warming {Agent}'s shared prompt failed; the first message will read it instead.", agent.Name); }
        finally
        {
            // Left running, its timers would send this copy of the chat to Engram as a conversation of its own.
            if (threads.TryRemove(key, out Thread? copy))
                copy.Discard();
        }
    }

    public async Task RestartAllServersAsync()
    {
        await StopAllServersAsync();
        await StartServersAsync(_allModels, _modelsPath);
    }

    private const int BRAIN_CHECK_MINUTES = 5;
    private CancellationTokenSource? brainWatchCts;

    // So edits made outside ARI (an SMB share, a git pull) are picked up.
    private void StartBrainWatch()
    {
        brainWatchCts = new CancellationTokenSource();
        CancellationToken ct = brainWatchCts.Token;
        _ = Task.Run(async () =>
        {
            using PeriodicTimer timer = new(TimeSpan.FromMinutes(BRAIN_CHECK_MINUTES));
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    try
                    {
                        IndexStats? stats = Brain.IndexIfChanged();
                        if (stats is not null)
                            logger.LogInformation("[Brain] files changed — re-indexed: {Notes} notes, {Edges} edges, {Aliases} aliases.",
                                stats.Notes, stats.Edges, stats.Aliases);
                    }
                    catch (Exception ex) { logger.LogWarning("[Brain] periodic re-index failed: {Err}", ex.Message); }
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    // DevMode never touches the real brain: everything runs against a fresh throwaway copy.
    private BrainConfig? realBrainConfig;
    private readonly object devModeLock = new();

    public void SetDevMode(bool on)
    {
        lock (devModeLock)
        {
            if (Shared.DevMode == on)
                return;
            Shared.SetDevMode(on);
            if (on)
                ClearDevThreads();
            if (realBrainConfig is null)
                return;
            BrainConfig config = new() { Enabled = realBrainConfig.Enabled, VaultPath = realBrainConfig.VaultPath, BackupPath = realBrainConfig.BackupPath, MaxBackups = realBrainConfig.MaxBackups };
            if (on)
                config.VaultPath = PrepareDevSandbox(config);
            IndexStats stats = Brain.Initialize(config);
            logger.LogWarning("Dev Mode switched {State}: brain is now {Root} ({Notes} notes).", on ? "ON" : "OFF", Brain.VaultRoot, stats.Notes);
        }
    }

    private static void ClearDevThreads()
    {
        // Only ever our own .devrun folder.
        if (Directory.Exists(Paths.PersistedThreadsDev))
            Directory.Delete(Paths.PersistedThreadsDev, recursive: true);
    }

    private string PrepareDevSandbox(BrainConfig config)
    {
        string real = Path.GetFullPath(config.VaultPath.Length > 0 ? config.VaultPath : Paths.Brain);
        string sandbox = real.TrimEnd(Path.DirectorySeparatorChar) + ".devrun";
        // A replay or rework still queued for the throwaway brain is work in flight on it: recopying the real brain would
        // throw that work away and let the job carry on over the wrong notes. ARI_DEVRUN_KEEP=1 keeps it in any case.
        bool workInFlight = Directory.Exists(Paths.ServerDir("MemoryQueue.devrun"))
            && Directory.EnumerateFiles(Paths.ServerDir("MemoryQueue.devrun")).Any(f => f.EndsWith(".replay.json") || f.EndsWith(".rework.json"));
        if ((workInFlight || Environment.GetEnvironmentVariable("ARI_DEVRUN_KEEP") == "1") && Directory.Exists(sandbox))
        {
            logger.LogWarning("DevMode: keeping last run's throwaway brain at {Sandbox} (ARI_DEVRUN_KEEP=1); your real brain at {Real} is untouched.", sandbox, real);
            return sandbox;
        }
        // Only ever our own .devrun copy. A dev brain can hold hours of Engram work, so it's zipped before it's replaced.
        if (Directory.Exists(sandbox))
        {
            // Without a copy it's kept as it is rather than lost.
            if (!BackUpDevSandbox(sandbox))
                return sandbox;
            Directory.Delete(sandbox, recursive: true);
        }
        if (Directory.Exists(real))
            CopyDirectory(real, sandbox);
        logger.LogWarning("DevMode: the brain for this run is a throwaway copy at {Sandbox}. Engram runs in full and its notes are written there; your real brain at {Real} is untouched.", sandbox, real);
        return sandbox;
    }

    private const int DEV_SANDBOX_COPIES = 5;

    private bool BackUpDevSandbox(string sandbox)
    {
        try
        {
            string dir = Paths.ServerDir("BrainCopies");
            Directory.CreateDirectory(dir);
            string zip = Path.Combine(dir, $"Brain.devrun-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(sandbox, zip, System.IO.Compression.CompressionLevel.Fastest, includeBaseDirectory: false);
            foreach (string old in Directory.GetFiles(dir, "Brain.devrun-*.zip").OrderByDescending(f => f).Skip(DEV_SANDBOX_COPIES))
                File.Delete(old);
            logger.LogWarning("DevMode: last run's throwaway brain was saved to {Zip} before being replaced.", zip);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError("DevMode: could not back up the throwaway brain at {Sandbox}, so it is kept for this run: {Error}", sandbox, ex.Message);
            return false;
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.GetDirectories(from))
            if (Path.GetFileName(dir) != ".ari")
                CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    public void Dispose()
    {
        Channels.Dispose();
        dreamOrchestrator?.Dispose();
        brainWatchCts?.Cancel();
        brainWatchCts?.Dispose();
        // No sweep here: one takes minutes and ARI.Console ends the process seconds after asking it to close.
        engram?.Dispose();
        foreach (Server server in _servers)
            server.Dispose();
        Embeddings.Stop();
    }
    /// ##########################


    /// ##########################
    ///     Brain backups
    /// ##########################
    public bool BrainAvailable => Brain.Ready;
    public string QueueBrainRework(IReadOnlyList<string>? scope, string? instructions) =>
        Brain.Ready ? $"Queued {Engram.QueueRework(scope, instructions)}; Engram starts on it the next time ARI is idle." : "Brain is not available.";

    public int QueuedBrainReworks => Engram.QueuedReworks().Count;

    public string BackupBrain()                   => Brain.Ready ? BrainBackup.Backup()            : "Brain is not available.";
    public List<BackupSummary> ListBrainBackups() => Brain.Ready ? BrainBackup.ListBackups() : new List<BackupSummary>();
    public string RestoreBrainBackup(string file) => Brain.Ready ? BrainBackup.RestoreBackup(file) : "Brain is not available.";
    /// ##########################


    /// ##########################
    ///     Prompting
    /// ##########################
    // Honoured on every send, including threads that already exist.
    public void ForcePipeline(string threadKey, ThreadPipeline pipeline)
    {
        forcedPipelines[threadKey] = pipeline;
        GetOrCreateThread(pipeline, threadKey);
    }

    public void ForceCodeThread(string threadKey) => ForcePipeline(threadKey, ThreadPipeline.Code);

    // Synchronous so the model can use filesystem tools in the same turn.
    public void BindProjectContext(string threadKey, string? rootPath, bool isVault, string? projectName = null, string? projectId = null)
    {
        if (!Threads.TryGetValue(threadKey, out Thread? thread))
            return;
        // The next message brings the new project's instructions and knowledge; the last project's would otherwise stay for good.
        if (projectId is not null && thread.ProjectId != projectId && thread.Medium != ThreadMedium.Channel)
            thread.PlatformContext = null;
        thread.ProjectId = projectId ?? thread.ProjectId;
        if (rootPath is null)
            return;

        // The brain vault is reached only through memory_tools, never the generic filesystem.
        if (Brain.Ready &&
            string.Equals(Path.GetFullPath(rootPath), Path.GetFullPath(Brain.VaultRoot),
                          StringComparison.OrdinalIgnoreCase))
            return;

        thread.FilesystemRoot  = rootPath;
        thread.ProjectName     = projectName ?? thread.ProjectName;
        thread.IsBrainVault = isVault;
        thread.Ct           = CancellationToken.None;
    }

    public void RefreshProjectMap(string threadKey)
    {
        if (Threads.TryGetValue(threadKey, out Thread? thread) && thread.ProjectId is { } project)
            ProjectKnowledge.RefreshCodeMap(project, thread);
    }

    public void UnbindProjectContext(string threadKey)
    {
        if (!Threads.TryGetValue(threadKey, out Thread? thread))
            return;
        if (thread.ProjectId is not null && thread.Medium != ThreadMedium.Channel)
            thread.PlatformContext = null;
        thread.FilesystemRoot = null;
        thread.ProjectName    = null;
        thread.ProjectId      = null;
        thread.IsBrainVault   = false;
    }

    // The only point at which a thread earns the right to be deleted.
    /// ##########################


    /// ##########################
    ///     Engram while idle
    /// ##########################
    // Memory never holds up a conversation: each trigger only queues a snapshot.

    // While nothing else is happening, the Reflector reads its own recent corrections and leaves suggestions for the owner to approve.
    private async Task ReflectionProposalLoop()
    {
        DateTime lastBusy = DateTime.UtcNow;
        while (true)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(10));
                // Engram's queued work comes first: these suggestion passes took the Deep server while a replay waited
                // behind them, unseen, because they are neither a thread nor logged as a run.
                if (!IsIdle || !MemoryQueueEmpty || CallQuiet.OnCall)
                {
                    lastBusy = DateTime.UtcNow;
                    continue;
                }
                if (DateTime.UtcNow - lastBusy < TimeSpan.FromMinutes(2) || Reflector.Current is not { } reflector)
                    continue;
                try
                {
                    int n = await BrainCuration.Suggest(reflector, 3, CancellationToken.None);
                    if (n > 0)
                        logger.LogInformation("[BrainCuration] left {N} suggestion(s) for the brain.", n);
                }
                catch (Exception ex) { logger.LogWarning("[BrainCuration] suggestion pass failed: {Err}", ex.Message); }
                List<string> lines = ReflectionProposals.Unanalysed(8, out int total);
                if (lines.Count == 0)
                    continue;
                List<ReflectionProposal> found = await reflector.Propose(lines, CancellationToken.None);
                ReflectionProposals.Add(found);
                ReflectionProposals.MarkAnalysed(total);
                if (found.Count > 0)
                    logger.LogInformation("[Reflector] left {N} suggestion(s) for review.", found.Count);
            }
            catch (Exception ex) { logger.LogWarning("[Reflector] suggestion pass failed: {Err}", ex.Message); }
        }
    }

    private static readonly TimeSpan memoryQueueIdle = TimeSpan.FromMinutes(10);
    private DateTime lastActivity = DateTime.UtcNow;

    private DateTime lastIdleReport = DateTime.MinValue;

    private bool IdleForMemory()
    {
        // It shares the graphics chip with her voice and her answers.
        if (CallQuiet.OnCall)
            return false;
        if (!IsIdle)
        {
            lastActivity = DateTime.UtcNow;
            ReportWhyNotIdle("busy: " + string.Join(", ", processingThreads.Keys));
            return false;
        }
        List<string> active = threads.Values.Where(t => !t.Internal && t.State is ThreadState.Active or ThreadState.Streaming).Select(t => t.Key).ToList();
        bool idle = active.Count == 0 || DateTime.UtcNow - lastActivity >= memoryQueueIdle;
        if (!idle)
            ReportWhyNotIdle("waiting on active conversation(s): " + string.Join(", ", active));
        return idle;
    }

    // Queued memory work that waits a long time says why, so a stall can be told from a hang.
    private void ReportWhyNotIdle(string why)
    {
        if (!Engram.QueuedReplays().Any() && !Engram.QueuedReworks().Any())
            return;
        if (DateTime.UtcNow - lastIdleReport < TimeSpan.FromMinutes(5))
            return;
        lastIdleReport = DateTime.UtcNow;
        logger.LogInformation("[Idle] memory work queued but not idle — {Why}.", why);
    }

    private async Task MemoryQueueLoop()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            try
            {
                if (!IdleForMemory() || engram is not { IsEnabled: true } e)
                    continue;
                if (Engram.QueuedSnapshots().FirstOrDefault() is not { } file)
                {
                    if (Engram.QueuedReplays().FirstOrDefault() is { } replay)
                    {
                        if (!await e.RunReplay(replay, IdleForMemory))
                            await Task.Delay(TimeSpan.FromMinutes(1));
                    }
                    else if (Engram.QueuedReworks().FirstOrDefault() is { } job)
                    {
                        if (!await e.RunRework(job, IdleForMemory))
                            await Task.Delay(TimeSpan.FromMinutes(1));
                    }
                    // Last in line: answers are rebuilt only once the brain has stopped changing.
                    else if (Memory.Current is { } memory)
                        await StandingAnswers.RefreshOne(memory, IdleForMemory);
                    continue;
                }
                (string key, string trigger) = Engram.SnapshotInfo(file);
                bool done = true;
                await SweepOrHandOff(key, trigger, async () => done = await e.SweepSnapshot(file));
                // A plugin took the sweep.
                if (File.Exists(file) && done)
                    Engram.DropSnapshot(file);
                // Gives the server a minute before retrying a snapshot the model couldn't answer.
                if (!done)
                    await Task.Delay(TimeSpan.FromMinutes(1));
            }
            catch (Exception ex)
            {
                logger.LogWarning("[Idle] memory queue: {Err}", ex.Message);
                await Task.Delay(TimeSpan.FromMinutes(1));
            }
        }
    }

    private async Task SweepOrHandOff(string key, string trigger, Func<Task> engramSweep)
    {
        HookSweep sweep = new(key, trigger);
        if (await PluginHooks.TakeMemorySweep(sweep) is { } taker)
            logger.LogInformation("[Idle] Plugin {Plugin} handled the memory sweep of {Key} instead of Engram.", taker, key);
        else
            await engramSweep();
        PluginHooks.Fire(p => p.OnMemorySweep(sweep));
    }

    private void OnThreadDormant(Thread thread)
    {
        bool canSweep = engram is not null && !thread.EngramProcessed && Engram.MaySweep(thread);
        if (!canSweep)
        {
            thread.EngramProcessed = true;
            return;
        }

        if (thread.Pipeline is ThreadPipeline.Dialogue or ThreadPipeline.Speech or ThreadPipeline.Code)
        {
            try { engram!.TakeSnapshot(thread, "dormant"); }
            catch (Exception ex) { logger.LogWarning("[Dormant] Engram snapshot failed for {Key}: {Err}", thread.Key, ex.Message); }
        }
        else
        {
            thread.EngramProcessed = true;
        }
    }

    public Task<bool> CloseThreadAsync(string threadKey)
    {
        if (!threads.TryGetValue(threadKey, out Thread? thread))
            return Task.FromResult(false);

        // Stops any active send before the sweep and delete.
        Cancel(threadKey);

        Broadcast(new AppEvent("threadDeleted", threadKey) { OwnerId = thread.OwnerId });

        // Honours the no-delete-before-Engram rule.
        if (engram is not null && !thread.Internal && thread.HasUserMessages)
        {
            if (thread.Pipeline is ThreadPipeline.Dialogue or ThreadPipeline.Speech or ThreadPipeline.Code)
            {
                try { engram.TakeSnapshot(thread, "closed"); }
                catch (Exception ex) { logger.LogWarning("[Close] Engram snapshot failed for {Key}: {Err}", threadKey, ex.Message); }
            }
        }

        thread.Delete();
        return Task.FromResult(true);
    }

    public bool AwarenessAvailable => awareness is not null;

    public async Task<bool> EvaluateAwareness(string transcript, string? context = null, CancellationToken ct = default)
    {
        if (awareness is null || string.IsNullOrWhiteSpace(transcript))
            return true;
        try
        {
            // No outer acquire: Agent.Prompt acquires this agent's queue per step, so an outer one would deadlock.
            return await awareness.IsAddressed(transcript, context, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Awareness] evaluation failed; assuming addressed.");
            return true;
        }
    }

    public async Task<bool> EvaluateTextAwareness(string threadKey, string latestMessage, CancellationToken ct = default)
    {
        if (awareness is null || string.IsNullOrWhiteSpace(latestMessage))
            return true;
        try
        {
            List<ThreadMessage> recent = threads.TryGetValue(threadKey, out Thread? thread)
                ? thread.GetChatHistory(maxMessages: 10)
                : [];
            // No outer acquire, for the same reason as EvaluateAwareness.
            return await awareness.ShouldRespond(recent, latestMessage, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Awareness] text evaluation failed; assuming addressed.");
            return true;
        }
    }

    public Task<string> Prompt(string threadKey, string prompt, string username, string? platformContext = null, List<Attachment>? messageAttachments = null, InferencePriority priority = InferencePriority.Normal)
    {
        // Replying means they've read it.
        unreadNotifier.Read(threadKey);
        return RouteThenWake(threadKey, prompt, username, platformContext, null, CancellationToken.None, messageAttachments, priority: priority);
    }

    public Task<string> PromptStreaming(string threadKey, string prompt, string username, string? platformContext, Func<string, Task> onDelta, CancellationToken ct = default, List<Attachment>? messageAttachments = null, string? localPath = null, InferencePriority priority = InferencePriority.Normal, SpeechSteeringContext? steering = null, Func<string, Task>? onTextDelta = null)
    {
        return RouteThenWake(threadKey, prompt, username, platformContext, onDelta, ct, messageAttachments, localPath, priority, steering, onTextDelta);
    }

    // A report can land between a turn's last step and its end, so checking after still wakes the thread.
    private async Task<string> RouteThenWake(string threadKey, string prompt, string username, string? platformContext, Func<string, Task>? onDelta, CancellationToken externalCt, List<Attachment>? messageAttachments = null, string? localPath = null, InferencePriority priority = InferencePriority.Normal, SpeechSteeringContext? steering = null, Func<string, Task>? onTextDelta = null)
    {
        if (threads.TryGetValue(threadKey, out Thread? hooked) && !hooked.Internal)
        {
            bool owner = hooked.OwnerId is not null && hooked.OwnerId == Shared.MasterUserId;
            HookMessage arrived = new(threadKey, prompt, owner, DateTime.Now);
            prompt = await PluginHooks.RewriteUserMessage(arrived);
            PluginHooks.Fire(p => p.OnUserMessage(arrived with { Text = prompt }));
        }
        try { return await Route(threadKey, prompt, username, platformContext, onDelta, externalCt, messageAttachments, localPath, priority, steering, onTextDelta); }
        finally { WakeIfPending(threadKey); }
    }
    /// ##########################


    /// ##########################
    ///     Waking a parent thread
    /// ##########################
    public event Action<string, string>? ThreadWoke;

    // She is waiting for a yes or no on screen.
    public event Action<string>? ApprovalWaiting;

    // The app draws these as a report chip, not a user message.
    public const string REPORT_AUTHOR = "Report";

    private readonly ConcurrentDictionary<string, byte> waking = new();

    internal void WakeIfPending(string threadKey)
    {
        if (IsThreadProcessing(threadKey) || waking.ContainsKey(threadKey))
            return;
        if (!threads.TryGetValue(threadKey, out Thread? thread) || thread.State == ThreadState.Deleted)
            return;
        if (!ParentReports.HasAny(threadKey) && !SubagentManager.HasUnwaited(thread))
            return;
        if (!waking.TryAdd(threadKey, 0))
            return;

        _ = Task.Run(() => WakeAsync(threadKey, thread));
    }

    private async Task WakeAsync(string threadKey, Thread thread)
    {
        string reply;
        try
        {
            string prompt = string.Join("\n\n", new[] { ParentReports.TakeAll(threadKey), SubagentManager.TakeUnwaitedResults(thread) }
                .Where(s => s is not null));
            if (prompt.Length == 0)
                return;
            logger.LogInformation("[Wake] ({Thread}) woken by sub-thread reports.", threadKey);
            // The thread's own platform context keeps its privacy as it was (a DM from anyone but the master user stays guarded).
            reply = await Route(threadKey, prompt, REPORT_AUTHOR, thread.PlatformContext, null, CancellationToken.None);
        }
        catch (OperationCanceledException) { return; }   // the user sent a message mid-wake; it carries on from there
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Wake] ({Thread}) failed: {Err}", threadKey, ex.Message);
            return;
        }
        finally { waking.TryRemove(threadKey, out _); }

        ThreadWoke?.Invoke(threadKey, reply);
        WakeIfPending(threadKey);
    }

    private async Task<string> Route(string threadKey, string prompt, string username, string? platformContext, Func<string, Task>? onDelta, CancellationToken externalCt, List<Attachment>? messageAttachments = null, string? localPath = null, InferencePriority priority = InferencePriority.Normal, SpeechSteeringContext? steering = null, Func<string, Task>? onTextDelta = null)
    {
        if (textingAgent is null)
            throw new ModelNotFoundException("Dialogue model is not loaded or is not enabled.");

        if (IsThreadProcessing(threadKey))
            Interrupt(threadKey);

        // So it doesn't compete with this live prompt.
        dreamOrchestrator?.NotifyUserActivity();

        // No outer acquire: Memory's Prompt acquires its own queue per step.

        CancellationTokenSource cts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalCt)
            : new CancellationTokenSource();
        processingThreads[threadKey] = cts;
        // So the watch client doesn't wait for the first delta.
        NotifyWatchers(threadKey);

        // Conversations on chat services always use Dialogue.
        if (threads.TryGetValue(threadKey, out Thread? channelThread) && channelThread.Medium == ThreadMedium.Channel)
        {
            Thread dlgThread = GetOrCreateThread(ThreadPipeline.Dialogue, threadKey, platformContext);
            return await graphPipeline!.ExecuteAsync(dlgThread, threadKey, prompt, username, platformContext, onDelta, cts, messageAttachments);
        }

        // Routing is deterministic: an explicit pin wins, then the bound project.
        threads.TryGetValue(threadKey, out Thread? existing);
        string? agent = existing?.Pipeline.ToString();

        if (forcedPipelines.TryGetValue(threadKey, out ThreadPipeline forced))
        {
            agent = forced.ToString();
            logger.LogInformation($"[Router] ({threadKey}) → {agent} (forced)");
        }
        else if (agent is null)
        {
            agent = "Dialogue";
        }

        // Voice and typing can share one conversation.
        if (agent is not "Code")
            agent = onTextDelta is not null ? "Speech" : agent == "Speech" ? "Dialogue" : agent;

        switch (agent)
        {
            case "Code":
            {
                Thread codeThread = Recategorise(ThreadPipeline.Code, threadKey, platformContext);
        // A message sent now folds into the Coder's turn instead of being refused.
        codeThread.OnUserSend();
                return await (codePipeline ?? (Pipeline)graphPipeline!).ExecuteAsync(codeThread, threadKey, prompt, username, platformContext, onDelta, cts, messageAttachments, localPath, onTextDelta);
            }
            case "Speech":
            {
                Thread speechThread = Recategorise(ThreadPipeline.Speech, threadKey, platformContext);
                speechPipeline?.SetSteering(threadKey, steering);
                return await (speechGraph ?? speechPipeline ?? (Pipeline)graphPipeline!).ExecuteAsync(speechThread, threadKey, prompt, username, platformContext, onDelta, cts, messageAttachments, localPath, onTextDelta);
            }
            default:
            {
                Thread dlgThread = Recategorise(ThreadPipeline.Dialogue, threadKey, platformContext);
                string reply = await graphPipeline!.ExecuteAsync(dlgThread, threadKey, prompt, username, platformContext, onDelta, cts, messageAttachments);
                return dlgThread.PendingCoderHandoff is { } brief
                    ? await RunCoderHandoff(dlgThread, brief, username, platformContext, onDelta, externalCt, localPath) ?? reply
                    : reply;
            }
        }
    }

    // Second half of a dialogue to coder handoff: the dialogue turn has finished.
    private async Task<string?> RunCoderHandoff(Thread dlgThread, string brief, string username, string? platformContext,
        Func<string, Task>? onDelta, CancellationToken externalCt, string? localPath)
    {
        dlgThread.PendingCoderHandoff = null;
        if (codePipeline is null)
            return null;

        string threadKey = dlgThread.Key;
        logger.LogInformation("[Router] ({Thread}) → Code (handoff from Dialogue)", threadKey);
        Thread codeThread = Recategorise(ThreadPipeline.Code, threadKey, platformContext);

        CancellationTokenSource cts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalCt)
            : new CancellationTokenSource();
        processingThreads[threadKey] = cts;
        NotifyWatchers(threadKey);

        // Without a task the Coder deliberates for minutes over what it was asked.
        string task = "[Handed off from the conversation side." +
                      (string.IsNullOrWhiteSpace(brief) ? "" : $" The hand-off says: {brief.Trim()}") +
                      " If the user asked for something concrete, do it. If they only asked to be moved here, don't plan or" +
                      " investigate: say in a line or two that you're here and ask what they want to work on.]";
        return await codePipeline.ExecuteAsync(codeThread, threadKey, task, username, platformContext, onDelta, cts,
            localPath: localPath, internalPrompt: true);
    }
    /// ##########################


    /// ##########################
    ///     Commands
    /// ##########################
    // Everything else reaches the master user's brain or the whole system.
    private static readonly string[] commandsForAnyone = ["/code", "/uncode"];

    // Callers decide from their own login or identity.
    public async Task<string?> HandleCommand(string? threadKey, string input, bool isMaster)
    {
        if (!isMaster && !commandsForAnyone.Contains(input.Trim().ToLowerInvariant()))
            return "That command is only for the master user.";

        // Shown straight away to acknowledge the command.
        if (threadKey is not null && threads.TryGetValue(threadKey, out Thread? cmdThreadPre))
            cmdThreadPre.AddItem(new CommandInput { Input = input, Timestamp = DateTime.Now });

        string trimmed = input.Trim().ToLowerInvariant();

        string? result;
        if (trimmed == "/code" || trimmed == "/uncode")
        {
            result = threadKey is null      ? "No active thread."
                   : trimmed == "/code"     ? "Switched to **Code** mode."
                   :                          "Switched to **Dialogue** mode.";
        }
        else
        {
            result = await commands.Handle(input, threadKey);
        }

        if (threadKey is not null && threads.TryGetValue(threadKey, out Thread? cmdThread))
        {
            if (result is not null)
                cmdThread.AddItem(new CommandResponse { Response = result, Timestamp = DateTime.Now });
            else
                cmdThread.DropLastCommandInput();
        }
        return result;
    }
    /// ##########################


    /// ##########################
    ///     Global event bus
    /// ##########################
    private void Broadcast(AppEvent evt)
    {
        foreach (Channel<AppEvent> ch in globalSubscribers.Values)
            ch.Writer.TryWrite(evt);
    }

    public void BroadcastProjectsChanged()
        => Broadcast(new AppEvent("projectsChanged", ""));

    // Including a server-initiated bind via bind_project.
    public void BroadcastThreadBound(string threadKey, string projectId)
        => Broadcast(new AppEvent("threadBound", threadKey, projectId));

    public IDisposable Subscribe(Channel<AppEvent> channel)
    {
        Guid id = Guid.NewGuid();
        globalSubscribers[id] = channel;
        return new SubscriberHandle(globalSubscribers, id, channel);
    }

    private void NotifyWatchers(string threadKey) => Broadcast(new AppEvent("threadUpdated", threadKey));

    private sealed class SubscriberHandle(
        ConcurrentDictionary<Guid, Channel<AppEvent>> registry,
        Guid id, Channel<AppEvent> channel) : IDisposable
    {
        public void Dispose()
        {
            registry.TryRemove(id, out _);
            channel.Writer.TryComplete();
        }
    }
    /// ##########################


    /// ##########################
    ///     WEB INTEGRATION
    /// ##########################
    public IReadOnlyList<LiveCallInfo> LiveCalls()
    {
        List<LiveCallInfo> result = new(liveCalls.Values);
        result.AddRange(threads.Values.Where(t => t.Internal).Select(t => t.LiveCall).Where(l => l is not null)!);
        return result;
    }

    public IReadOnlyList<LlmCallStat> CallStats()
    {
        List<LlmCallStat> result = new();

        foreach (KeyValuePair<string, Thread> entry in threads)
            foreach (ThreadItem item in entry.Value.History)
            {
                if (item is Response resp && (resp.Data.CompletionTokens > 0 || resp.Data.PromptTokens > 0))
                    result.Add(new LlmCallStat(entry.Value.Pipeline.ToString(), entry.Key, resp.Timestamp,
                        resp.Data.CompletionTokens, resp.Data.OutputTokenLimit,
                        resp.Data.PromptTokens, resp.Data.ContextTokenLimit,
                        resp.Data.HadImageAttachments, resp.Data.EstimatedTextPromptTokens,
                        resp.Data.ImageTokenLimit));
            }

        result.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return result;
    }

    public IDisposable WatchThread(string threadKey, Channel<bool?> channel)
    {
        Channel<AppEvent> appCh = Channel.CreateUnbounded<AppEvent>(new UnboundedChannelOptions { SingleReader = true });
        IDisposable handle = Subscribe(appCh);
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (AppEvent evt in appCh.Reader.ReadAllAsync())
                {
                    if (evt.ThreadKey != threadKey)
                        continue;
                    channel.Writer.TryWrite(evt.Type == "threadDeleted" ? null : true);
                    if (evt.Type == "threadDeleted")
                        break;
                }
            }
            catch { /* channel completed */ }
            channel.Writer.TryComplete();
        });
        return handle;
    }

    public sealed record RunningTask(string Kind, string Label, DateTime Started);

    // Background work the chat shows as "running tasks": images get their own wording.
    public List<RunningTask> RunningTasks(string threadKey)
    {
        List<RunningTask> list = AsyncToolJobs.For(threadKey)
            .Where(j => j.State == AsyncToolJobs.JobState.Running)
            .Select(j => j.ToolName is "generate_image" or "edit_image"
                ? new RunningTask("image", j.ToolName == "edit_image" ? "Editing image" : "Generating image", j.Started)
                : new RunningTask("task", j.ToolName.Replace('_', ' '), j.Started))
            .ToList();
        list.AddRange(SubagentManager.Running(threadKey).Select(r => new RunningTask("task", r.Title, r.Started)));
        return list.OrderBy(t => t.Started).ToList();
    }

    public bool IsThreadProcessing(string threadKey) => processingThreads.ContainsKey(threadKey);

    public void NotifyThreadUpdated(string threadKey)
    {
        if (threads.TryGetValue(threadKey, out Thread? thread))
            thread.RaiseUpdated();
    }

    public bool IsEngramSweeping(string threadKey) => engram?.IsSaving(threadKey) ?? false;
    public int? EngramSweepingAt(string threadKey) => engram?.SweepingAt(threadKey);


    // 0 disables interval sweeping.
    public int GetEngramTurnInterval() => engram?.TurnsBeforeSweep ?? 0;

    // Takes effect on the next completed exchange.
    public void SetEngramTurnInterval(int turns)
    {
        if (engram is not null)
            engram.TurnsBeforeSweep = Math.Max(0, turns);
    }

    public async Task<List<(string Entity, bool IsNew, string Excerpt, bool Sensitive)>> DebugExtractOnly(string threadKey)
        => engram is null ? new() : await engram.DebugExtractOnly(threadKey);

    public ThreadPhase GetThreadPhase(string threadKey) => threadPhases.TryGetValue(threadKey, out ThreadPhase p) ? p : ThreadPhase.Idle;

    // Background work such as dreams runs only while idle.
    public bool IsIdle => processingThreads.IsEmpty;

    // Dreams don't count.
    public bool MemoryQueueEmpty => engram is null || !engram.HasWork;

    public bool SetThreadPersona(string threadKey, string personaId)
    {
        if (!threads.TryGetValue(threadKey, out Thread? thread))
        {
            // The app makes a conversation's key before its first message.
            pendingPersonas[threadKey] = personaId;
            return true;
        }
        thread.PersonaId = personaId;
        return true;
    }

    private readonly ConcurrentDictionary<string, string> pendingPersonas = new();

    public bool ConversationActive =>
        threads.Values.Any(t => !t.Internal &&
            t.State is ThreadState.Unread or ThreadState.Active or ThreadState.Streaming or ThreadState.Inactive);

    // Only the manual /brainscan and /proactive commands need it.
    private static string PersistentDataDir => Paths.PersistentData;
    /// ##########################


    /// ##########################
    ///     Dreaming on/off
    /// ##########################
    // Persisted here now there is no Scheduler module.

    private static string DreamingStatePath => Path.Combine(PersistentDataDir, "Dreaming.json");

    public bool DreamingEnabled
    {
        get => dreamingEnabled;
        set
        {
            dreamingEnabled = value;
            try
            {
                Directory.CreateDirectory(PersistentDataDir);
                File.WriteAllText(DreamingStatePath, JsonSerializer.Serialize(new DreamingState(value)));
            }
            catch (Exception ex) { logger.LogWarning(ex, "[Dream] Could not persist dreaming state."); }
            logger.LogInformation("[Dream] Dreaming {State}.", value ? "enabled" : "disabled");
        }
    }

    private sealed record DreamingState(bool Enabled);

    private static bool LoadDreamingState()
    {
        try
        {
            if (File.Exists(DreamingStatePath))
                return JsonSerializer.Deserialize<DreamingState>(File.ReadAllText(DreamingStatePath))?.Enabled ?? false;
        }
        catch { /* fall through to off */ }
        return false;
    }

    // Short on purpose: oldest LastRefactored first means each run covers new ground.

    public void RecordAriMessage(string threadKey, string text, string? platformContext = null)
    {
        Thread thread = GetOrCreateThread(ThreadPipeline.Dialogue, threadKey, platformContext);
        thread.AddItem(new Response
        {
            Content   = ContentBlock.Parse(text),
            Timestamp = DateTime.Now,
            State     = State.Complete,
            IsVisible = true,
        });
        thread.RaiseUpdated();
    }

    internal Thread ConversationThread(string threadKey) => GetOrCreateThread(ThreadPipeline.Dialogue, threadKey);

    internal bool HasThread(string threadKey) =>
        threads.TryGetValue(threadKey, out Thread? t) && t.State != ThreadState.Deleted;

    internal void CloseThreadWhenIdle(string threadKey) => _ = Task.Run(async () =>
    {
        while (IsThreadProcessing(threadKey))
            await Task.Delay(500);
        await CloseThreadAsync(threadKey);
    });

    public string CreateProactiveDialogueThread(string assistantText, string? title = null, string? dreamContext = null)
    {
        string threadKey = $"web-{Guid.NewGuid():N}";
        Thread thread = GetOrCreateThread(ThreadPipeline.Dialogue, threadKey,
            platformContext: string.IsNullOrWhiteSpace(dreamContext) ? null : dreamContext);
        if (!string.IsNullOrWhiteSpace(title))
            thread.Title = title;
        // A dream or reminder is Ari reaching out to her master user, so the thread and push are theirs.
        thread.OwnerId = Shared.MasterUserId;
        thread.AddItem(new Response
        {
            Content   = ContentBlock.Parse(assistantText),
            Timestamp = DateTime.Now,
            State     = State.Complete,
            IsVisible = true,
        });
        // A proactive opener awaits the reply, else goes unread, dormant, deleted.
        thread.StartUnread();

        // A failed push must not lose the thread.
        PushIfUnseen(thread, threadKey);

        return threadKey;
    }

    // A reminder that answers in the app runs as a real turn in the chat it lands in, so she has her tools (pictures,
    // files, the web), her thinking shows, and anything she makes belongs to a chat that still exists afterwards.
    // Discord and phone calls only carry the finished words, so those still run on a hidden thread first.
    public async Task FireReminderAsync(string prompt, string context, string title, CancellationToken ct = default)
    {
        if (graphPipeline is null)
            throw new ModelNotFoundException("Dialogue model is not loaded or is not enabled.");

        (string untagged, string how) = ReachBy.Untag(context);
        (context, ReminderPlace place) = ReminderPlace.Untag(untagged);
        string? fromThread = place.NewChat ? null : place.SetIn;
        string brief = place.Slept ? WakeBrief(prompt) : ReminderBrief(prompt, title);

        if (how is not (ReachBy.DISCORD or ReachBy.CALL))
        {
            // A chat that has gone quiet, or closed and been saved, is opened again: "in this chat" used to hold for only a few minutes.
            bool inOrigin = fromThread is not null && ReopenPersisted(fromThread) is { State: not ThreadState.Deleted };
            if (place.Slept && !inOrigin)
            {
                logger.LogInformation("[Reminder] not waking in {Key}: that conversation has been deleted.", fromThread);
                return;
            }
            string key = inOrigin ? fromThread! : CreateReminderThread(title, context);
            Thread target = threads[key];
            // Never cut off something the user is in the middle of; the reminder waits its turn.
            for (int waited = 0; IsThreadProcessing(key) && waited < REMINDER_WAIT_SECONDS && !ct.IsCancellationRequested; waited += 5)
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            // The same as ThreadsController does for every owner message, so her tools are all there.
            target.IsAdminChat     = true;
            target.HasMemoryAccess = true;
            ToolFactories.SyncPinned(target);
            Broadcast(new AppEvent("threadUpdated", key));
            target.AsleepAgain = false;
            await Route(key, brief, REPORT_AUTHOR, target.PlatformContext, null, ct);
            if (!target.AsleepAgain)
                target.StartUnread();
            Broadcast(new AppEvent("threadUpdated", key));
            Broadcast(new AppEvent("streamingFinished", key));
            if (!target.AsleepAgain)
                PushIfUnseen(target, key);
            logger.LogInformation("[Reminder] '{Title}' ran as a turn in {Where} ({Key}).", title, inOrigin ? "the conversation it was set in" : "a new conversation", key);
            return;
        }

        string scratchKey = $"reminder-scratch-{Guid.NewGuid():N}";
        Thread scratch = new Thread(ThreadPipeline.Dialogue, scratchKey, context) { Internal = true };
        threads[scratchKey] = scratch;

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string reply;
        try
        {
            reply = await graphPipeline.ExecuteAsync(scratch, scratchKey, brief, "reminder", context, onDelta: null, cts);
        }
        finally
        {
            threads.TryRemove(scratchKey, out _);
        }

        // A call to the conversation it was set in rings there; the reply is left in the chat when the ringing ends.
        if (how == ReachBy.CALL && fromThread is not null && threads.TryGetValue(fromThread, out Thread? callOrigin) && callOrigin.State is not (ThreadState.Deleted or ThreadState.Dormant)
            && callOrigin.OwnerId is { Length: > 0 } caller && callOrigin.Medium != ThreadMedium.Channel && Calls.Start(fromThread, caller, reply) is not null)
            return;
        await ReachOwner(reply, title, ReachBy.Tag(context, how), mayRingAtNight: true);
    }

    private const int REMINDER_WAIT_SECONDS = 600;

    private string CreateReminderThread(string title, string context)
    {
        string threadKey = $"web-{Guid.NewGuid():N}";
        Thread thread = GetOrCreateThread(ThreadPipeline.Dialogue, threadKey, platformContext: string.IsNullOrWhiteSpace(context) ? null : context);
        thread.Title   = title;
        // Ari reaching out to her master user, so the thread and push are theirs.
        thread.OwnerId = Shared.MasterUserId;
        return threadKey;
    }

    private const int QUIET_FROM_HOUR = 23, QUIET_UNTIL_HOUR = 8;

    // Whatever was chosen, it always arrives: anything that can't be done that way becomes a message in the app.
    private async Task ReachOwner(string text, string title, string taggedContext, bool mayRingAtNight)
    {
        (string context, string how) = ReachBy.Untag(taggedContext);
        if (how == ReachBy.DISCORD && await Channels.MessageOwner(ContentBlock.PlainText(text), context))
            return;
        bool night = DateTime.Now.Hour is >= QUIET_FROM_HOUR or < QUIET_UNTIL_HOUR;
        if (how == ReachBy.CALL && (mayRingAtNight || !night) && Shared.MasterUserId is { Length: > 0 } master && Calls.RingingFor(master) is null)
        {
            Calls.Start(CreateCallThread(master, title, context), master, ContentBlock.PlainText(text));
            return;
        }
        CreateProactiveDialogueThread(text, title, context);
    }

    internal static string ReminderBrief(string note, string title) =>
        $"[A reminder you set earlier is due now: \"{title}\". The owner isn't waiting on this; you are reaching out to them.]\n\n" +
        $"Your note for this moment:\n{note.Trim()}\n\n" +
        "Do what the note asks, now: if it says to send, make, find or check something (pictures, a file, a look at the web), " +
        "use your tools to do it and include the result. If it only says to tell or ask them something, just write that. " +
        "Either way, finish with your message to them in your own voice. Leave anything the note only mentions in passing " +
        "(contacting someone else, changing something) for them to say yes to.";

    internal const string WOKE_UP = "[You put yourself to sleep in this chat, and that time is up.";

    internal static string WakeBrief(string note) =>
        WOKE_UP + " Nobody has written; you are carrying on by yourself.]\n\n" +
        $"Your note:\n{note.Trim()}\n\n" +
        "Do it now, with your tools. If it isn't ready yet, sleep again and say so in a few words. Otherwise finish with your message to them.";

    /// ##########################
    ///     Calling people
    /// ##########################
    private PhoneCalls? calls;
    public PhoneCalls Calls => calls ??= new PhoneCalls(Broadcast, LeaveCallMessage, logger, GetReadyFor);

    // The ringing is spent loading the conversation, so she isn't still reading it when they pick up.
    private void GetReadyFor(PhoneCall call)
    {
        CallQuiet.Enter();
        // A little longer than the ringing, as the app takes a moment to open once they answer.
        _ = call.Ended.Task.ContinueWith(_ => Task.Delay(TimeSpan.FromSeconds(10))).Unwrap().ContinueWith(_ => CallQuiet.Leave());
        _ = Task.Run(async () =>
        {
            try
            {
                if (Modules.Voice is { } voice)
                    await voice.Synthesise("Hi.", CancellationToken.None);
                if (threads.TryGetValue(call.ThreadKey, out Thread? thread))
                    await PrepareCall(call.ThreadKey, thread.IsAdminChat, SPEECH_CONTEXT, call.OwnerId == Shared.MasterUserId ? Engram.ReadStoredUserName() : null);
            }
            catch (Exception ex) { logger.LogWarning("[Call] ({Thread}) getting ready while it rings failed: {Error}", call.ThreadKey, ex.Message); }
        });
    }

    public const string SPEECH_CONTEXT =
        "You are in a live, spoken voice conversation. Answer in a sentence or two unless they ask for more, easy to say aloud. " +
        "Keep the wit dry and light: one quip at most, only when it fits. Don't guess at who they're with, why they're asking or what they're doing. " +
        "Do not use markdown, lists, headings, or code blocks — plain spoken sentences only. Open with a short first sentence, so they hear you sooner. " +
        "When they say goodbye or ask you to hang up, call hang_up: saying goodbye alone leaves the line open. " +
        "You answer straight away, without thinking first. Only for a hard decision, a sum or a plan, call think, which tells them you're thinking and gives you time; everything else you just answer. " +
        "Your memory has already been searched for what they just said. Search it yourself only for something specific they asked about that isn't there, twice at most, then answer with what you have. " +
        "Before any tool but think, say in a few words that you're checking: they hear nothing while it runs. " +
        "If something needs research or several tools, " +
        "say in a few words that you're on it and hand it to spawn_agent, then keep talking; you'll get the result and can tell them.";

    /// <summary>Added to a spoken message that asks for a search or looks hard: left to herself she answered both off the top of her head, and got them wrong.</summary>
    public static string BeforeAnswering(string message) =>
        AsksToSearch(message) ? SEARCH_NOTE
        : ThinkAloud.LooksHard(message) ? "\n[Voice: if this takes working out (a sum, a decision, a plan), call think before you say anything.]" : "";

    // Told only to search, she said "checking now" and then made the answer up, so Agent also requires a tool call when this is in the message.
    internal const string SEARCH_NOTE = "\n[Voice: the answer to this has to be looked up, and they've just heard you say you're looking. Search the web now, then tell them what you found.]";

    public static bool AsksToSearch(string message) =>
        asksToSearch.IsMatch(message) || changesOverTime.IsMatch(message) && !aboutThem.IsMatch(message);

    // Asked these in passing, she gave a price, a version or opening hours from her training, a year or more old, without a doubt in her voice.
    private static readonly Regex changesOverTime = new(
        @"\b((what('s| is| are)|which|how much|when) .*\b(latest|newest|most recent)\b|how much (is|are|does|do) .*\b(cost|the|a|an)\b|what('s| is) the (price|cost|weather|forecast|score|exchange rate)\b" +
        @"|(is|are|when does|when do|what time (does|do|is)) .*\b(open|close|shut|closed)\b|who('s| is) the (current |new )?(prime minister|president|ceo|chancellor|king|queen|head|manager|champion)\b|who won\b|(any|what's the) news\b|(is|has) .*\b(released|come out|out yet)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // About them, her, or something in the room: that's for memory, or for nobody's website.
    private static readonly Regex aboutThem = new(@"\b(my|mine|your|yours|our|ours|i|i'm|i've|we|we're|you|you're|me|us|this|that|these|those)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Asked for in words. "Look at", "search your memory" and "have you looked" are something else.
    private static readonly Regex asksToSearch = new(
        @"\b(look (it|that|this|them|something|\w+ \w+)? ?up(?! (to|at)\b)|look(ing)? (online|on the (web|internet))|(search|check|find|look)\b.{0,40}\b(online|internet|web)|((can|could|would|will) you (please )?|^|please |and |just )(search|google)(?! (your|my|our)\b) |search (for|up)|do a (quick )?search)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Threads with a voice call open, and what hangs each one up.
    private readonly ConcurrentDictionary<string, (Action HangUp, Action<string> Say)> openCalls = new();
    public bool InCall(string threadKey) => openCalls.ContainsKey(threadKey);
    public string? TakeCallOpener(string threadKey) => Calls.TakeOpener(threadKey);

    /// <summary>Speaks in her current reply, ahead of what she is still writing.</summary>
    internal void SayOnCall(string threadKey, string text)
    {
        if (openCalls.TryGetValue(threadKey, out (Action HangUp, Action<string> Say) call))
            call.Say(text);
    }

    public IDisposable CallOpened(string threadKey, Action hangUp, Action<string> say)
    {
        openCalls[threadKey] = (hangUp, say);
        CallQuiet.Enter();
        return new CallHandle(() =>
        {
            openCalls.TryRemove(new KeyValuePair<string, (Action, Action<string>)>(threadKey, (hangUp, say)));
            _ = CatchUpAfterCall();
            if (callsForOthers.ContainsKey(threadKey))
                _ = ReportCall(threadKey);
        });
    }

    // The summary is written by the same model on the same graphics chip, and after each reply it ran exactly while that reply was being spoken.
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> summariesOwed = new();

    // People ring straight back when a call drops, and the work that had waited made her first answer take twenty seconds.
    private static readonly TimeSpan quietAfterCall = TimeSpan.FromMinutes(1);

    private async Task CatchUpAfterCall()
    {
        await Task.Delay(quietAfterCall);
        CallQuiet.Leave();
        if (context is null || !openCalls.IsEmpty)
            return;
        foreach (string threadKey in summariesOwed.Keys)
            if (summariesOwed.TryRemove(threadKey, out ConcurrentQueue<string>? said) && !said.IsEmpty)
                await context.RebuildFromTranscript(threadKey, string.Join("\n", said));
    }

    private sealed class CallHandle(Action close) : IDisposable
    {
        public void Dispose() => close();
    }

    internal bool HangUp(string threadKey)
    {
        if (!openCalls.TryGetValue(threadKey, out (Action HangUp, Action<string> Say) call))
            return false;
        call.HangUp();
        return true;
    }

    private static readonly TimeSpan reconnectGrace = TimeSpan.FromSeconds(30);
    // Calls made to someone else, and the conversation each one answers to.
    private readonly ConcurrentDictionary<string, (string ParentKey, string Name)> callsForOthers = new();

    /// <summary>Rings another person for the conversation it was asked in. Their side is a conversation of their own, without the owner's memories. Null when they are already being rung.</summary>
    internal PhoneCall? CallPerson(string parentKey, Person person, string? device, string opener, string brief)
    {
        if (Calls.RingingFor(person.Id) is not null)
            return null;
        string threadKey = CreateCallThread(person.Id, $"Call from {AssistantName.Name}", admin: false);
        threads[threadKey].Brief = $"You rang {person.Name} because you were asked to, from another conversation. What they need to know and what is wanted from them:\n{brief.Trim()}\n" +
                                   "What they say is passed back when the call ends, so tell them you'll pass it on. Say nothing else about the person who asked.";
        callsForOthers[threadKey] = (parentKey, person.Name);
        PhoneCall? call = Calls.Start(threadKey, person.Id, opener, device: device);
        if (call is null)
        {
            callsForOthers.TryRemove(threadKey, out _);
            return null;
        }
        _ = call.Ended.Task.ContinueWith(t =>
        {
            if (t.Result != CallState.Answered && callsForOthers.TryRemove(threadKey, out _))
                ParentReports.Send(parentKey, threadKey, $"[Your call to {person.Name} was {(t.Result == CallState.Declined ? "declined" : "not answered")}. Your opening words were left for them as a message in A·R·I.]");
        }, TaskScheduler.Default);
        return call;
    }

    private async Task ReportCall(string threadKey)
    {
        // A lost signal isn't the end of the call.
        await Task.Delay(reconnectGrace);
        if (InCall(threadKey) || !callsForOthers.TryRemove(threadKey, out (string ParentKey, string Name) call))
            return;
        List<string> said = threads.TryGetValue(threadKey, out Thread? thread)
            ? thread.History.OfType<Prompt>().Where(p => p.IsVisible).Select(p => "- " + VoiceNotes.Strip(p.Text ?? "").Replace("\n", " ")).TakeLast(12).ToList() : [];
        ParentReports.Send(call.ParentKey, threadKey, $"[Your call with {call.Name} has ended.]\n" +
            (said.Count > 0 ? "What they said, exactly as it was heard:\n" + string.Join("\n", said) : "They said nothing."));
    }

    private string CreateCallThread(string ownerId, string title, string? context = null, bool admin = true)
    {
        string threadKey = $"web-{Guid.NewGuid():N}";
        Thread thread = GetOrCreateThread(ThreadPipeline.Dialogue, threadKey, platformContext: string.IsNullOrWhiteSpace(context) ? null : context);
        thread.Title           = title;
        thread.OwnerId         = ownerId;
        thread.IsAdminChat     = admin;
        thread.HasMemoryAccess = admin;
        return threadKey;
    }

    public PhoneCall? StartTestCall(string ownerId, bool admin, int delaySeconds)
    {
        if (Calls.RingingFor(ownerId) is not null)
            return null;
        string threadKey = CreateCallThread(ownerId, "Test call", admin: admin);
        PhoneCall? call = Calls.Start(threadKey, ownerId, "Hey, it works. This is just a test, so hang up whenever you like.", isTest: true, delaySeconds);
        // Nobody picked up, so the empty chat goes too.
        _ = call?.Ended.Task.ContinueWith(t => t.Result == CallState.Answered ? Task.CompletedTask : CloseThreadAsync(threadKey), TaskScheduler.Default);
        return call;
    }

    /// <summary>They talked over her: her reply is kept only as far as they heard it, so she never thinks she told them the rest.</summary>
    public void CutReply(string threadKey, string heard, bool stillWriting)
    {
        if (!threads.TryGetValue(threadKey, out Thread? thread))
            return;
        string? kept = heard.Length > 0 ? heard + "-" : null;
        if (stillWriting)
        {
            thread.CutReplyTo        = kept;
            thread.preserveOnCancel  = kept is not null;
            return;
        }
        if (thread.History.LastOrDefault() is not Response last)
            return;
        if (kept is null)
            thread.History.Remove(last);
        else
            last.Content = ContentBlock.Parse(kept);
        thread.RaiseUpdated();
    }

    // Her first words belong in the chat whether or not they were heard, but never in the middle of a turn.
    private async Task LeaveCallMessage(string threadKey, string text)
    {
        for (int waited = 0; IsThreadProcessing(threadKey) && waited < 60; waited++)
            await Task.Delay(500);
        if (!threads.TryGetValue(threadKey, out Thread? thread) || thread.State == ThreadState.Deleted)
            return;
        thread.AddItem(new Response { Content = ContentBlock.Parse(text), Timestamp = DateTime.Now, State = State.Complete, IsVisible = true });
        if (!InCall(threadKey))
            thread.StartUnread();
        Broadcast(new AppEvent("threadUpdated", threadKey));
        Broadcast(new AppEvent("streamingFinished", threadKey));
    }
    /// ##########################

    private async Task SendProactivePush(string body, string threadKey, string? ownerId)
    {
        try { await (Modules.WebPush?.SendPushNotification(body, url: $"/?thread={threadKey}", title: "Ari", ownerUserId: ownerId, tag: $"ari-{threadKey}") ?? Task.CompletedTask); }
        catch (Exception ex) { logger.LogWarning("[Push] notification failed for thread '{Key}': {Msg}", threadKey, ex.Message); }
    }

    private async Task ClearProactivePush(string threadKey, string? ownerId)
    {
        try { await (Modules.WebPush?.ClearPushNotification($"ari-{threadKey}", ownerId) ?? Task.CompletedTask); }
        catch (Exception ex) { logger.LogWarning("[Push] clearing the notification failed for thread '{Key}': {Msg}", threadKey, ex.Message); }
    }

    // Long enough for the device showing it to say so.
    private static readonly TimeSpan notifyAfter = TimeSpan.FromSeconds(10);

    /// <summary>Someone has this chat in front of them now.</summary>
    public void Seen(string threadKey) => unreadNotifier.Read(threadKey);

    private void PushIfUnseen(Thread thread, string threadKey)
    {
        if (thread.Internal || thread.OwnerId is null || thread.Pipeline is not (ThreadPipeline.Dialogue or ThreadPipeline.Code))
            return;
        unreadNotifier.ReplyFinished(threadKey, thread.OwnerId);
    }

    public void NotifyTyping(string threadKey)
    {
        lastActivity = DateTime.UtcNow;
        if (threads.TryGetValue(threadKey, out Thread? t))
            t.OnUserTyping();
    }

    public Thread GetOrCreateCodeThread(string threadKey)
    {
        if (codeArchitect is null)
            throw new InvalidOperationException("Coder agent not loaded");
        return GetOrCreateThread(ThreadPipeline.Code, threadKey);
    }

    public Thread GetOrCreateDialogueThread(string threadKey)
        => GetOrCreateThread(ThreadPipeline.Dialogue, threadKey);
    /// ##########################


    /// ##########################
    ///     Persistent Threads
    /// ##########################

    public sealed record PersistedThreadInfo(string Key, string? OwnerId, string? Title, string? CustomTitle, string Pipeline, DateTime LastMessageAt, string? ProjectName, string? FilesystemRoot);

    public IReadOnlyList<PersistedThreadInfo> ListPersistedThreads() =>
        !UserSettings.PersistedThreads.Enabled
            ? []
            : PersistedThreads.ListMeta().Where(m => !threads.ContainsKey(m.Key))
                .Select(m => new PersistedThreadInfo(m.Key, m.OwnerId, m.Title, m.CustomTitle, m.Pipeline, m.LastMessageAt, m.ProjectName, m.FilesystemRoot)).ToList();

    public PersistedThreadInfo? GetPersistedInfo(string key) =>
        UserSettings.PersistedThreads.Enabled && PersistedThreads.ReadMeta(key) is { } m
            ? new PersistedThreadInfo(m.Key, m.OwnerId, m.Title, m.CustomTitle, m.Pipeline, m.LastMessageAt, m.ProjectName, m.FilesystemRoot)
            : null;

    public (int Count, long Bytes) PersistedStats() =>
        UserSettings.PersistedThreads.Enabled ? PersistedThreads.Stats() : (0, 0);
    // Never registered, so it has no timers and no hooks.
    public Thread? LoadPersistedForView(string key)
    {
        if (!UserSettings.PersistedThreads.Enabled || !PersistedThreads.Exists(key))
            return null;
        // Its saved pipeline, so a coding chat opens dark like it was.
        ThreadPipeline pipeline = Enum.TryParse(PersistedThreads.ReadMeta(key)?.Pipeline, out ThreadPipeline saved) ? saved : ThreadPipeline.Dialogue;
        Thread view = new(pipeline, key);
        return PersistedThreads.Restore(key, view) ? view : null;
    }

    public Thread? ReopenPersisted(string key)
    {
        if (threads.TryGetValue(key, out Thread? live))
            return live;
        if (!UserSettings.PersistedThreads.Enabled || !PersistedThreads.Exists(key))
            return null;

        // So a coding conversation comes back to the Coder.
        ThreadPipeline pipeline = Enum.TryParse(PersistedThreads.ReadMeta(key)?.Pipeline, out ThreadPipeline saved)
                                  && saved is ThreadPipeline.Code && codeArchitect is not null ? ThreadPipeline.Code : ThreadPipeline.Dialogue;
        Thread thread = GetOrCreateThread(pipeline, key);
        if (!PersistedThreads.Restore(key, thread))
        {
            threads.TryRemove(key, out _);
            return null;
        }
        engram?.MarkHistoryRestored(key, PersistedThreads.ReadMeta(key)?.EngramSwept ?? Engram.ConversationCount(thread));
        ReloadUsedTools(thread);
        Broadcast(new AppEvent("threadUpdated", key));
        return thread;
    }

    // Her history shows the tools she used, so she believes she still has them and never searches; a restored
    // conversation that came back with only the pinned set looped on workarounds instead.
    private void ReloadUsedTools(Thread thread)
    {
        IEnumerable<string> used = thread.History.OfType<Response>()
            .SelectMany(r => r.Trace ?? [])
            .Where(s => s.Kind == TraceKind.ToolCall && s.Name is not null)
            .Select(s => s.Name!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        List<string> loaded = new();
        foreach (string name in used)
        {
            if (thread.tools.ContainsKey(name) || !ToolFactories.TryBuild(name, thread, out Tool tool))
                continue;
            tool.Register(thread);
            loaded.Add(name);
        }
        if (loaded.Count > 0)
            logger.LogInformation("[Thread] ({Thread}) restored with the tools it had used: {Tools}.", thread.Key, string.Join(", ", loaded));
    }

    public bool DeletePersisted(string key)
    {
        if (!PersistedThreads.Exists(key))
            return false;
        string? savedOwner = GetPersistedInfo(key)?.OwnerId;
        PersistedThreads.Delete(key);
        Broadcast(new AppEvent("threadDeleted", key) { OwnerId = savedOwner });
        return true;
    }

    // CustomTitle also stops auto-renaming.
    public bool SetCustomTitle(string key, string? customTitle)
    {
        customTitle = string.IsNullOrWhiteSpace(customTitle) ? null : customTitle.Trim();

        if (threads.TryGetValue(key, out Thread? live))
        {
            live.CustomTitle = customTitle;
            Broadcast(new AppEvent("threadUpdated", key));
            return true;
        }
        if (!UserSettings.PersistedThreads.Enabled || !PersistedThreads.Exists(key))
            return false;

        bool ok = PersistedThreads.UpdateCustomTitle(key, customTitle);
        if (ok)
            Broadcast(new AppEvent("threadUpdated", key));
        return ok;
    }
    public int DeleteAllPersisted()
    {
        int n = PersistedThreads.DeleteAll();
        Broadcast(new AppEvent("threadDeleted", ""));
        return n;
    }
    /// ##########################


    /// ##########################
    ///     Engram eval harness (additive; not used by the live app)
    /// ##########################
    // So a sweep can be tested without driving the live Dialogue pipeline.
    public Thread SeedScriptedThread(string threadKey, IReadOnlyList<ThreadMessage> turns)
    {
        Thread thread = GetOrCreateThread(ThreadPipeline.Dialogue, threadKey);
        thread.Seed(turns);
        return thread;
    }

    public async Task<bool> RunEngramSweepAsync(string threadKey)
    {
        if (engram is null)
            return false;
        await engram.RunEngram(threadKey, "eval");
        return true;
    }

    // Set by the API module, which owns the store.
    public static Func<string?>? ConventionsProvider { get; set; }

    public static Task StartMcpServersAsync() => McpTools.ReloadAsync();

    public static Action<string>? ConventionsSaver { get; set; }

    public void SetCodeThreadContext(string threadKey, string? projectMap, string? conventions, string? rules)
        => codeArchitect?.SetThreadContext(threadKey, projectMap, conventions, rules);

    // The desktop client always needs code-aware handling.
    public async Task<string> PromptCodeStreaming(
        string              threadKey,
        string              prompt,
        string              username,
        string?             platformContext,
        Func<string, Task>  onDelta,
        CancellationToken   ct        = default,
        string?             localPath = null)
    {
        if (codeArchitect is null)
            throw new InvalidOperationException("Coder agent not loaded");
        // No outer acquire: codeArchitect.Prompt acquires its own queue per step.
        CancellationTokenSource cts = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : new CancellationTokenSource();
        processingThreads[threadKey] = cts;
        Thread codeThread = GetOrCreateThread(ThreadPipeline.Code, threadKey, platformContext);
        return await codePipeline!.ExecuteAsync(codeThread, threadKey, prompt, username, platformContext, onDelta, cts, localPath: localPath);
    }

    public (int used, int limit) GetContextStats(string threadKey)
        => textingAgent?.GetContextStats(threads.TryGetValue(threadKey, out Thread? t) ? t : null) ?? (0, 0);

    public void Cancel(string threadKey)
    {
        if (processingThreads.TryGetValue(threadKey, out CancellationTokenSource? cts))
            cts.Cancel();

        // Aborting a parent must abort its live sub-threads too.
        if (threads.TryGetValue(threadKey, out Thread? thread))
            foreach (Thread child in thread.Children)
                Cancel(child.Key);
    }

    public void Interrupt(string threadKey)
    {
        if (threads.TryGetValue(threadKey, out Thread? thread))
            thread.preserveOnCancel = true;
        Cancel(threadKey);
    }

    // So the Coder's tool layer can enforce it.
    public void SetSafeMode(string threadKey, bool on)
    {
        if (threads.TryGetValue(threadKey, out Thread? thread))
            thread.SafeMode = on;
    }

    // Unlike Interrupt, the turn is not cancelled; the message is queued.
    public string? RevertEdits(string threadKey, int replies = 1)
        => threads.TryGetValue(threadKey, out Thread? thread) ? thread.Edits.RevertLast(replies, excludeCurrent: IsThreadProcessing(threadKey)) : null;

    public bool Interject(string threadKey, string username, string text, List<Attachment> attachments, string? clientId = null)
    {
        if (string.IsNullOrWhiteSpace(text) && attachments.Count == 0)
            return false;
        if (!threads.TryGetValue(threadKey, out Thread? thread))
            return false;
        // Busy from the moment the message arrives, not only once she is writing.
        if (thread.State != ThreadState.Streaming && !IsThreadProcessing(threadKey))
            return false;

        thread.Interject(username, text, attachments, clientId);
        return true;
    }
    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    private void CleanScratchpads()
    {
        string scratchpadRoot = Paths.ServerDir("Scratchpad");
        if (!Directory.Exists(scratchpadRoot))
            return;

        // A kept thread's scratchpad holds its pictures and files, so it survives restarts along with the thread.
        HashSet<string> kept = new(StringComparer.OrdinalIgnoreCase);
        foreach (PersistedThreads.Meta meta in PersistedThreads.ListMeta())
            if (meta.FilesystemRoot is { } root)
                kept.Add(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar));

        int deleted = 0;
        foreach (string dir in Directory.GetDirectories(scratchpadRoot))
        {
            if (kept.Contains(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar)))
                continue;
            try
            {
                Directory.Delete(dir, recursive: true);
                deleted++;
            }
            catch (Exception ex) { logger.LogWarning("[LLM] Scratchpad cleanup failed for {Dir}: {Err}", dir, ex.Message); }
        }

        if (deleted > 0)
            logger.LogInformation("[LLM] Cleaned up {Count} stale scratchpad(s) from previous run.", deleted);
    }
    /// ##########################


/// ##########################
///     Data types
/// ##########################
    public record InternalThreadInfo(string Key, string AgentName, DateTime LastMessageAt, int MessageCount);

    public record LlmCallStat(
        string   AgentName,
        string   ThreadKey,
        DateTime Timestamp,
        int      CompletionTokens,
        int      OutputTokenLimit,
        int      PromptTokens              = 0,
        int      ContextTokenLimit         = 0,
        bool     HadImageAttachments       = false,
        int      EstimatedTextPromptTokens = 0,
        int      ImageTokenLimit           = 0)
    {
        public int EstimatedImageTokens =>
            HadImageAttachments ? Math.Max(0, PromptTokens - EstimatedTextPromptTokens) : 0;
    }
}
