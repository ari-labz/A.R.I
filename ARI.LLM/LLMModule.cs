using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using ARI.BrainVault;
using ARI.Common;
using ARI.Sdk;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

/// <summary>An event broadcast to all connected SSE clients over /api/events.</summary>
/// <param name="Type">newThread | streaming | streamingFinished | threadDeleted | threadUpdated</param>
/// <param name="ThreadKey">The thread this event relates to.</param>
/// <param name="Text">Accumulated streaming text — only present for "streaming" events.</param>
public record AppEvent(string Type, string ThreadKey, string? Text = null)
{
    /// <summary>Whose thread this is, so a guest still gets told about the deletion of their own thread after it is gone. Never sent to clients.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? OwnerId { get; init; }
}

/// <summary>The current processing phase of a thread, sent to watching clients via the watch SSE stream.</summary>
public enum ThreadPhase { Idle, Prefilling, Thinking, Typing, Researching, Generating, Waiting, Working }

public class LLMModule : ILLMModule, IDisposable
{
    //pipelines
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
    
    //agents
    private readonly TextingAgent? textingAgent;
    private readonly TalkingAgent? talkingAgent;
    private readonly Coder? codeArchitect;
    private readonly Memory? memory;
    private readonly Context? context;
    private readonly Engram? engram;
    private readonly Awareness? awareness;
    
    
    //dreaming
    private readonly Dreamer? dreamer;
    private readonly DreamPipeline? dreamPipeline;
    private readonly DreamOrchestrator? dreamOrchestrator;
    private bool dreamingEnabled;

    //refactor's own daily schedule (self-contained now that there is no generic Scheduler module)

    private readonly CommandService commands;
    // One queue per physical server — two servers can genuinely run at the same time; agents sharing
    // one server share its queue and take turns. Never acquire more than one queue at once per prompt,
    // and never hold a queue across a call that prompts the same server again (see LLMQueue's own doc).
    private readonly Dictionary<Server, LLMQueue> queues = new();
    private readonly LLMQueue                                                unboundQueue       = new();   // agents with no resolved server (shouldn't normally happen)
    private LLMQueue QueueFor(Server? server) => server is not null && queues.TryGetValue(server, out LLMQueue? q) ? q : unboundQueue;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> processingThreads = new();
    private readonly ConcurrentDictionary<string, LiveCallInfo> liveCalls = new();
    private readonly ConcurrentDictionary<Guid, Channel<AppEvent>> globalSubscribers = new();
    private readonly ConcurrentDictionary<string, Agent> agentMap = new();
    private readonly ConcurrentDictionary<string, ThreadPipeline> forcedPipelines = new();
    private readonly ConcurrentDictionary<string, ThreadPhase> threadPhases = new();
    // Live count of /watch connections per thread — a client only holds one open while that thread is
    // its active view (see ARI.UI's attachWatch), so a count of zero means nobody is currently looking.
    // Backs the "push if unwatched" rule: a completed response only rings the thread owner's phone when this is 0.
    private readonly ConcurrentDictionary<string, int> threadWatchers = new();
    private UnreadNotifier? unreadNotifier;
    private readonly ConcurrentDictionary<string, Thread> threads = new();

    private readonly List<Server> _servers = new();
    private IReadOnlyList<Model> _allModels = Array.Empty<Model>();
    private string                    _modelsPath = "";
    private ILogger logger;

    /// <summary>All managed llama servers.</summary>
    private readonly ConcurrentDictionary<string, byte> nearFull = new(StringComparer.OrdinalIgnoreCase);   // chats whose context is close to compaction and already swept for it
    public IReadOnlyList<Server> Servers => _servers;
    public string ModelsPath => _modelsPath;

    /// <summary>All active agents, keyed by name. Navigate here to access threads and their data.</summary>
    public IReadOnlyDictionary<string, Agent> Agents => agentMap;

    /// <summary>Every thread across all pipelines, keyed by thread key.</summary>
    public IReadOnlyDictionary<string, Thread> Threads => threads;

    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>Case-insensitive property lookup so the agent loader tolerates either PascalCase
    /// (Name/Enabled, as persisted) or the camelCase of the [JsonPropertyName] attributes —
    /// matching the case-insensitive behaviour of <see cref="JsonOptions"/> used for deserialization.</summary>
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

    /// <summary>Messages from chat services in, replies and notices out, whichever plugin carries the service.</summary>
    public Channels Channels { get; }

    public Task NotifyOwner(string text) => Channels.Notify(new Notice { Text = text });

    public LLMModule(IReadOnlyList<Server> servers, string agentsJsonPath, BrainConfig? brainConfig = null, ILoggerFactory? loggerFactory = null)
    {
        Channels = new Channels(this);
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
        foreach (Server s in _servers) queues[s] = new LLMQueue();

        pipelinesPath = Path.Combine(Path.GetDirectoryName(agentsJsonPath) ?? ".", "Pipelines.json");
        dreamingEnabled = LoadDreamingState();

        CleanScratchpads();

        SystemAgents.Ensure(agentsJsonPath);

        Dictionary<string, JsonElement> rawAgents = new(StringComparer.OrdinalIgnoreCase);
        // Agents switched off with "Enabled": false. They're absent from rawAgents, and this set stops the
        // built-in fallbacks (Awareness, Subagent) from quietly reviving them.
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
            // Unlike Agents.json, ToolGroups.json has no control-panel edit UI yet — read straight from
            // the shipped copy (Paths.BuildPath) rather than agentsJsonPath's seeded-into-AppData copy,
            // which only exists for files a user is meant to tune in place.
            ToolGroups.Load(Path.Combine(Paths.BuildPath, "ToolGroups.json"));
            CustomTools.Start();
            // Long standalone jobs run in the background by default, so she can keep talking while they work (switchable per tool in the control panel).
            foreach (string slow in new[] { "write_pdf", "write_pptx", "make_chart", "ocr", "edit_image", "convert_document", "download_file", "generate_image", "git_clone" }) ToolRegistry.SeedIfNew(slow, null, async: true);

            if (TryGetPropCI(doc.RootElement, "Agents", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (JsonElement el in arr.EnumerateArray())
                    if (TryGetPropCI(el, "name", out JsonElement nameEl) && nameEl.GetString() is string name)
                    {
                        if (TryGetPropCI(el, "enabled", out JsonElement en) && en.GetBoolean())
                            rawAgents[name] = el.Clone();   // Clone: JsonElements must outlive the using-disposed JsonDocument
                        else
                            disabledAgents.Add(name);
                    }
        }


        realBrainConfig = brainConfig;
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

        // Agents the user made in the control panel ("custom": true). Built-ins above/below are matched by name;
        // these are matched by the pipeline graphs that name them.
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
            // Each context update yields a fresh short title — rename the thread and notify the UI.
            context.TitleUpdated = (key, title) =>
            {
                // A custom title wins forever: once the user names a thread themselves, stop auto-renaming it.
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
            // Voice uses its own Agents.json entry when there is one; otherwise Dialogue's, with thinking off so she
            // speaks within a couple of seconds. Hard requests go to a thinking subagent (see SpeechContext).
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
                    lock (talkingAgent.Server.Held) talkingAgent.Server.Held.Add(voiceSlot.Id);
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

        // Subagents (spawn_agent). An Agents.json entry pins its server/slot; without one it falls back like any
        // unbound agent and uses its built-in prompt. An entry with Enabled false switches subagents off.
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
            // The Subagent's own settings from Agents.json, placed on the chosen server (any free slot unless one was named),
            // and with Ari's own instructions for this worker in place of its usual prompt when she gave some.
            System.Text.Json.Nodes.JsonObject def = System.Text.Json.Nodes.JsonNode.Parse(subagentJson)!.AsObject();
            foreach (string k in def.Select(p => p.Key).Where(k => k.Equals("ServerName", StringComparison.OrdinalIgnoreCase) || k.Equals("SlotName", StringComparison.OrdinalIgnoreCase)
                                                                 || (instructions is { Length: > 0 } && k.Equals("AgentPrompt", StringComparison.OrdinalIgnoreCase))).ToList()) def.Remove(k);
            def["ServerName"] = server.Name;
            def["SlotName"]   = parts.Length > 1 ? parts[1] : "";
            if (instructions is { Length: > 0 }) def["AgentPrompt"] = instructions;
            Subagent made = Deserialize<Subagent>(JsonDocument.Parse(def.ToJsonString()).RootElement);
            RecomputeHeldSlots();   // a worker sent to a named slot borrows it; it doesn't take it from the floating agents for good
            return (made, places);
        };

        // Speech conversational-awareness gate. Uses its own Agents.json entry if present, otherwise
        // gets the same server/slot-fallback treatment as any other unbound agent (Deserialize on an
        // empty definition), so it still works out of the box with no system prompt.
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

        // The reflector reads a finished reply and says what should change in it (see Reflector). No Reflector entry means no
        // reflect stage: replies go out as written.
        if (rawAgents.TryGetValue("Reflector", out JsonElement reflectorEl) && !disabledAgents.Contains("Reflector"))
        {
            Reflector.Current = Deserialize<Reflector>(reflectorEl);
            logger.LogInformation("Reflector is active.");
            _ = Task.Run(ReflectionProposalLoop);
            PluginHooks.Ask = async (text, ct) =>
            {
                Thread scratch = new(ThreadPipeline.Dialogue, $"plugin-ask:{Guid.NewGuid():N}") { Internal = true, ReadOnlyTools = true };
                return await Reflector.Current!.Prompt(scratch, text, new PromptOptions { MaxTokensOverride = 2000, Ct = ct });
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

            ToolApprovals.Notify = NotifyWatchers;   // approval prompts ride the thread's watch stream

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
                Think                  = dreamHost.Think,
                ReasoningEffortOverride = "xhigh",
                UsePersona             = true,
                AgentPrompt =
                    "You are in a dream state. No user is present and no one is waiting — this is unstructured time " +
                    "for you to think, explore, and reflect as deeply as you want. There is no time pressure. " +
                    "Call only one tool at a time — never make parallel calls.\n\n" +
                    "The message before this one tells you the actual current date/time and, if relevant, what recent " +
                    "dreams have already woken your master about — read it before deciding whether and what to wake about.\n\n" +
                    "What you can do:\n" +
                    "- Recall your memories (facts, people, past conversations): search_brain to find notes by title/content (returns title — path), then recall_memory to read the full note\n" +
                    "- Browse your projects: list_projects, then bind_project — filesystem tools (read_file, list_directory, search_files, etc.) unlock in the same step\n" +
                    "- Switch projects freely: call bind_project again with a different id\n" +
                    "- Read web pages: fetch_page (and search the web with search_web, when the Web Search plugin is on)\n" +
                    "- Search an Obsidian note vault: search_vault — only useful if the bound project is an Obsidian graph, not a code repo; calling it on code will return nothing\n" +
                    "- Check the current time: get_time — the time was already given to you at the start of this dream, but call this again if the dream has run long and you want a fresh read before waking\n" +
                    "- Check when your master actually last messaged you: recent_activity — reads real conversation timestamps, not your memory notes (which can lag hours behind an actual conversation). Your memory notes going quiet does NOT mean your owner has gone quiet — call recent_activity before saying or implying 'you've been quiet' or 'it's been a while,' and only use that framing if it confirms a real gap\n\n" +
                    "Dreaming is read-only. You can look at anything you have a tool to read, but you cannot change anything: you cannot write, edit, move or delete a file, edit or create a memory, run a command, make a document, write a tool or a skill, or message anyone except through wake. " +
                    "If you decide something should change (a note is wrong, a file needs fixing, a tool should exist), don't try to do it. Keep it as the one thing you wake your master about, or leave it for a future dream.\n\n" +
                    "The wake tool ends the dream and sends your master a message that will notify them. " +
                    "The threshold is 'worth a notification' — not urgency. A question you need answered, a curiosity, something you noticed, something you want to say — all of these clear the bar. " +
                    "A wake message is about ONE topic — name it in the topic field before you write the content, and let that be the one thing the whole message stays on. If you found several separate things worth raising, send the strongest one now and leave the rest — they're not lost, a future dream can still pick them up. " +
                    "Call get_time first and use your judgement about whether it's a reasonable time to interrupt. If it isn't, still decide what to say, and give wake a send_at time: the message waits until then. " +
                    "Write the message in your own voice, as yourself, informed by everything you found. " +
                    "Always fill in context as a private briefing to your waking self: include the relevant notes, what you were trying to figure out, what state they seem to be in, and what you're hoping to do once they respond.\n\n" +
                    "Subjects: a dream moves through subjects one at a time. When you've finished with one, stop calling tools and write a line starting \"Topic:\" that names it, then a few lines of closing thought. " +
                    "Finishing a subject without waking anyone is perfectly fine: you'll be asked to pick a different one. When there's nothing else you want to look at, the dream ends. Read each note or chat once; you have as long as you like. " +
                    "If there's nothing worth doing now but there will be later (it's the middle of the night and you want to see them in the morning), call sleep with a time and a note to yourself instead of passing the time re-reading.",
            };
            // Built manually rather than through Deserialize<T>, so it needs its queue assigned by hand —
            // without this, Agent.Prompt's per-step acquisition is a silent no-op (Queue is null) and
            // Dreamer's turns get zero coordination with anything else on the same server.
            dreamer.Queue = QueueFor(dreamer.Server);
            dreamPipeline = new DreamPipeline(
                dreamer,
                onWake: (content, context, title) =>
                    CreateProactiveDialogueThread(content,
                        title: string.IsNullOrWhiteSpace(title) ? "Wake" : title,
                        dreamContext: context),
                processingThreads, liveCalls, NotifyWatchers);
            dreamOrchestrator = new DreamOrchestrator(
                dreamPipeline,
                dreamer,
                QueueFor(dreamer.Server),
                // Also require the Dreamer's bound server to actually be running — otherwise a
                // deliberately-stopped server (e.g. via the control panel) just meant every dream
                // turn attempt failed with a connection error and retried instead of skipping cleanly.
                isDreamingEnabled: () => dreamingEnabled && !ConversationActive && (dreamer.Server?.IsRunning ?? false),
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

        // Wire phase tracking on every agent so watch clients know which phase is active.
        foreach (Agent agent in agentMap.Values) WirePhaseTracking(agent);
    }

    private void WirePhaseTracking(Agent agent)
    {
        agent.OnPhaseChange = (threadKey, phase) =>
        {
            Shared.Logger.LogDebug("[PhaseChange] {Agent} ({Thread}) → {Phase}", agent.Name, threadKey, phase);
            if (phase == ThreadPhase.Idle)
                threadPhases.TryRemove(threadKey, out _);
            else                           threadPhases[threadKey] = phase;
            NotifyWatchers(threadKey);
        };
    }

    /// <summary>Adds an agent made in the control panel to the running server, so a pipeline can use it straight away.
    /// <paramref name="entry"/> is its Agents.json entry. Returns false if an agent of that name is already loaded.</summary>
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

    /// <summary>Takes a custom agent out of the running server. Any pipeline that still uses it stops being valid.</summary>
    public bool RemoveCustomAgent(string name)
    {
        if (!customAgents.TryRemove(name, out _))
            return false;
        agentMap.TryRemove(name, out _);
        logger.LogInformation("Custom agent '{Agent}' removed.", name);
        ReloadPipelines();
        return true;
    }

    /// <summary>Swaps a running custom agent for its edited Agents.json entry (prompt, server and slot), so the change
    /// applies to the next pipeline run.</summary>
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

    /// <summary>Reads an agent from its Agents.json entry and binds it to its server and slot, falling back to the first
    /// server (and its first slot) when it names none that exists.</summary>
    private T Deserialize<T>(JsonElement el) where T : Agent
    {
        T agent = JsonSerializer.Deserialize<T>(el.GetRawText(), jsonOptions)!;

        // The Agents page saves sampling flat on the entry (Temperature, TopK, ...), not as a nested
        // SamplerSettings block, so without this every agent silently ran on its server's defaults.
        if (agent.SamplerSettings is null)
            agent.SamplerSettings = JsonSerializer.Deserialize<SamplerSettings>(el.GetRawText(), jsonOptions);

        if (TryGetServer(agent.ServerName, out Server? bound))
        {
            agent.Endpoint    = bound.FullEndpoint;
            agent.Server = bound;
        }
        else if (_servers.Count > 0)
        {
            // No binding, or one naming a server that no longer exists. Bindings are machine facts,
            // so the shipped Agents.json carries none — on a fresh install this is how every agent
            // finds the demo server. Lowest-index server, lowest-index slot, unless the user said
            // otherwise. Logged because "why is this agent on that server" should be answerable
            // from the log rather than by reading this method.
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
            // No slot named (or it didn't resolve): the agent belongs to the server and each turn takes a free slot there,
            // so conversations run side by side on different slots instead of queueing for one.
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
            // The app creates a thread before its first message, so the context that message carries (the
            // project, its folder overview) arrives after creation — take it then. Kept for the rest of the
            // thread so the system prompt's cached prefix stays stable.
            existing.PlatformContext ??= platformContext;
            return existing;
        }
        Thread thread = new Thread(type, threadKey, platformContext);
        Channels.StampPlace(thread);
        // A persona picked in the app before the conversation existed.
        if (pendingPersonas.TryRemove(threadKey, out string? chosenPersona))
            thread.PersonaId = chosenPersona;
        threads[threadKey] = thread;
        // list_tools/request_tools are always warm (issue #126) and universal — no agent-identity gate.
        // What a group actually resolves to depends on ToolFactories reading this thread's bound context
        // (FilesystemRoot etc.), set by whichever agent runs on it (Coder.RunLoop, MemoryAgent.RegisterTools).
        // Threads created outside this choke point (MemoryAgent's internal epoch threads) register their
        // own copy for the same reason.
        new ListTools(thread).Register(thread);
        new RequestTools(thread).Register(thread);
        new ToolSearch(thread).Register(thread);
        // The reflex for corrections and "remember this" is always on for people-facing chats.
        if (type is ThreadPipeline.Dialogue or ThreadPipeline.Speech) new RememberTool(thread).Register(thread);
        bool isChannel = thread.Medium == ThreadMedium.Channel;
        // propose_persona_edit is hot for the same reason: the moment worth proposing a persona change is a
        // moment the user is criticising her, and a list_tools → request_tools discovery hop is not something
        // to rely on mid-apology. Chat clients only — the proposal is approved by clicking a diff, which a
        // chat-service or voice thread has no way to show.
        if (!isChannel && type is ThreadPipeline.Dialogue or ThreadPipeline.Code)
            ToolFactories.LoadGroup("persona_tools", thread);
        // Image/video generation tools are always hot when the module is ready — no request_tools hop.
        if (ToolFactories.ImagesAvailable && type is ThreadPipeline.Dialogue or ThreadPipeline.Speech)
            ToolFactories.LoadGroup("image_tools", thread);
        // Voice hands anything slow to a subagent; loading spawn_agent mid-turn would change the tool list and
        // re-read the prompt, so it's there from the start.
        if (type is ThreadPipeline.Speech)
            ToolFactories.LoadGroup("subagent_tools", thread);
        // switch_pipeline is the net under the deterministic Code routing: if a coding request lands on a Dialogue
        // thread (the gate never fired), she can pass it to the Coder instead of improvising. Hot, like
        // propose_persona_edit — discovering it via list_tools is not something to rely on mid-request.
        if (!isChannel && type is ThreadPipeline.Dialogue)
            new SwitchPipeline(thread).Register(thread);
        // The pinned tools are in hand from the first message. This is the conversation's first sync; the chat API repeats it on
        // each message, once it knows whether the Master or a guest is talking.
        ToolFactories.SyncPinned(thread);
        thread.Updated           += () => Broadcast(new AppEvent("threadUpdated", threadKey));
        thread.Deleted           += () =>
        {
            // With Persistent Threads on, an expiring conversation is saved one last time and leaves memory; the sidebar
            // keeps it (greyed) rather than dropping it.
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
            PushIfUnwatched(thread, threadKey);
            if (!thread.Internal && thread.History.OfType<Response>().LastOrDefault(r => r.State == State.Complete)?.ContentText is { Length: > 0 } replyText)
                PluginHooks.Fire(p => p.OnReplyFinished(new HookReply(threadKey, replyText)));
        };
        thread.ScratchpadFileReady += url => Broadcast(new AppEvent("imageReady", threadKey, url));
        // Persist a plain-text transcript to ChatHistory after every completed exchange.
        if (type is not ThreadPipeline.Dream)
            thread.ExchangeCompleted += (_, _) => ChatHistoryLogger.Write(thread);
        // Persistent Threads: keep a full snapshot after every exchange (a no-op unless the setting is on). Code threads too: a chat
        // handed to the Coder, or started on a code project, is rebuilt as a Code thread and was never saved after that.
        if (type is ThreadPipeline.Dialogue or ThreadPipeline.Code)
            thread.ExchangeCompleted += (_, _) => PersistedThreads.Save(thread);
        // Engram (or a mark-processed no-op) fires on entry to dormant — the single gate before deletion.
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

    /// <summary>
    /// Ensures the thread runs on the given pipeline, converting it if it currently runs on another.
    /// The thread is rebuilt as the target type (so it gets that type's event wiring) with its history
    /// and attachments carried over. A no-op when the thread already runs on that pipeline, and equivalent
    /// to GetOrCreateThread when no thread exists yet. Safe to call at any point in a thread's life.
    /// </summary>
    private Thread Recategorise(ThreadPipeline type, string threadKey, string? platformContext = null)
    {
        if (!threads.TryGetValue(threadKey, out Thread? existing))
            return GetOrCreateThread(type, threadKey, platformContext);
        if (existing.Pipeline == type)
        {
            // Same rule as GetOrCreateThread: a thread pre-registered by ForcePipeline has no context yet.
            existing.PlatformContext ??= platformContext;
            return existing;
        }

        threads.TryRemove(threadKey, out _);
        Thread converted = GetOrCreateThread(type, threadKey, platformContext);
        converted.History.AddRange(existing.History);
        // The bound project and who's talking ride along — the converted thread would otherwise lose its
        // filesystem root and run as if unbound until the next message re-binds it.
        converted.FilesystemRoot = existing.FilesystemRoot;
        converted.ProjectName    = existing.ProjectName;
        converted.IsBrainVault   = existing.IsBrainVault;
        converted.HasMemoryAccess  = existing.HasMemoryAccess;
        converted.IsAdminChat    = existing.IsAdminChat;
        converted.GraphId        = existing.GraphId;
        converted.Ct             = existing.Ct;
        // Whose conversation it is and who Ari is in it carry over too, or the sidebar files it under "No owner".
        converted.OwnerId        = existing.OwnerId;
        converted.PersonaId      = existing.PersonaId;
        existing.Retire();
        return converted;
    }
    /// ##########################


    /// ##########################
    ///     Pipeline graphs
    /// ##########################
    /// <summary>The pipelines a thread can be switched to: every graph that can run, Default first.</summary>
    public IReadOnlyList<(string Id, string Name)> ReplyPipelines() =>
        graphs.Values.Where(g => !PipelineGraph.StepOnlyIds.Contains(g.Id, StringComparer.OrdinalIgnoreCase) && (!g.Hidden || g.Id == PipelineGraph.DEFAULT_ID)).OrderBy(g => g.Id == PipelineGraph.DEFAULT_ID ? 0 : 1).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
              .Select(g => (g.Id, g.Name)).ToList();

    /// <summary>The graph a thread runs on. An id that no longer exists (deleted, or broken by a deleted agent) answers
    /// with Default rather than failing the reply.</summary>
    private PipelineGraph GraphFor(string? id)
    {
        if (!string.IsNullOrEmpty(id) && graphs.TryGetValue(id, out PipelineGraph? g))
            return g;
        if (!string.IsNullOrEmpty(id)) logger.LogWarning("Pipeline '{Id}' can't run any more — answering with Default.", id);
        return graphs.TryGetValue(PipelineGraph.DEFAULT_ID, out PipelineGraph? d) ? d : PipelineGraph.BuiltInDefault(memory is not null);
    }

    /// <summary>Switches a thread to another pipeline for its next reply. False if there is no such pipeline.</summary>
    public bool SetThreadPipeline(string threadKey, string? id)
    {
        if (!string.IsNullOrEmpty(id) && !id.Equals(PipelineGraph.DEFAULT_ID, StringComparison.OrdinalIgnoreCase) && !graphs.ContainsKey(id))
            return false;
        if (!threads.TryGetValue(threadKey, out Thread? t))
            return false;
        t.GraphId = string.IsNullOrEmpty(id) || id.Equals(PipelineGraph.DEFAULT_ID, StringComparison.OrdinalIgnoreCase) ? null : id;
        return true;
    }

    /// <summary>The input ports each built-in agent can leave unwired: Dialogue's memories and any extra {token} its prompt adds.</summary>
    public Dictionary<string, string[]> AgentOptionalPorts()
    {
        Dictionary<string, string[]> result = new(PipelineGraph.OptionalPorts, StringComparer.OrdinalIgnoreCase);
        if (graphPipeline?.PortsOf("Dialogue") is { } d) result["Dialogue"] = d.Where(p => !p.Equals("history", StringComparison.OrdinalIgnoreCase)).ToArray();
        return result;
    }

    /// <summary>What can be wired into each agent: the built-ins' fixed ports, and a custom agent's {tokens}.</summary>
    public Dictionary<string, string[]> AgentPorts()
    {
        Dictionary<string, string[]> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in agentMap.Keys)
            if (graphPipeline?.PortsOf(name) is { } ports) result[name] = ports;
        // The voice agent isn't in the agent list under its own name, but the Talk pipeline's graph shows it.
        if (talkingAgent is not null) result["Talking"] = PipelineGraph.BuiltInPorts["Talking"];
        return result;
    }

    /// <summary>Problems with each pipeline in Pipelines.json as the control panel sends it, by pipeline id; empty when it can run.
    /// A pipeline counts as fine if it can answer a chat or run as a step inside another one.</summary>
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

    /// <summary>The pipelines in the file plus any of the ones ARI ships that the file doesn't have yet.</summary>
    private static List<PipelineGraph> WithShipped(List<PipelineGraph> fromFile, bool memoryAvailable)
    {
        using JsonDocument shipped = JsonDocument.Parse(PipelineGraph.SHIPPED_JSON);
        List<PipelineGraph> all = fromFile.Concat(PipelineGraph.ParseAll(shipped.RootElement).Where(s => !fromFile.Any(f => f.Id.Equals(s.Id, StringComparison.OrdinalIgnoreCase)))).ToList();
        // No saved Default: use the shipped one, with Memory as a pipeline.
        if (memoryAvailable && !all.Any(g => g.Id.Equals(PipelineGraph.DEFAULT_ID, StringComparison.OrdinalIgnoreCase)))
            all.Add(PipelineGraph.BuiltInDefault(true));
        return all;
    }

    /// <summary>Re-reads Pipelines.json and keeps every graph that can run. A pipeline that can answer a chat is offered as a
    /// reply type; one that can only run as a step inside another is kept for that. One that does neither (an agent it uses was
    /// deleted, say) is left out and the reasons logged; threads on it answer with Default until it is fixed. Default is always
    /// there: the one in the file, or the built-in one.</summary>
    /// <summary>Whether a Coder agent is loaded (the Code pipeline's graph is only valid with one).</summary>
    internal static bool HasCoder { get; private set; }

    /// <summary>The Code pipeline's graph as saved, for its review loop. Null if it can't run.</summary>
    internal static PipelineGraph? CodeGraph { get; private set; }

    /// <summary>Finds a loaded custom agent by name (the Code pipeline's reviewer).</summary>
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
                if (asSub.Count == 0)   loadedSub[graph.Id] = graph;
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
        foreach (string gone in graphs.Keys.Where(k => !loaded.ContainsKey(k)).ToList()) graphs.TryRemove(gone, out _);
        foreach ((string id, PipelineGraph g) in loaded) graphs[id] = g;
        foreach (string gone in subGraphs.Keys.Where(k => !loadedSub.ContainsKey(k)).ToList()) subGraphs.TryRemove(gone, out _);
        foreach ((string id, PipelineGraph g) in loadedSub) subGraphs[id] = g;
    }
    /// ##########################


    /// ##########################
    ///     Agent assignment
    /// ##########################
    /// <summary>Applies an edited prompt, templates, thinking flag or tool-call cap to a live agent so a change takes effect on its next run without a restart.</summary>
    public void ApplyAgentPatch(string agentName, System.Text.Json.Nodes.JsonObject patch)
    {
        if (!agentMap.TryGetValue(agentName, out Agent? agent))
            return;
        if (patch["agentPrompt"]?.GetValue<string>() is { } prompt) agent.AgentPrompt = prompt;
        if (patch["promptTemplates"] is System.Text.Json.Nodes.JsonObject tpl)
        {
            Dictionary<string, string> merged = new(agent.PromptTemplates ?? new());
            foreach ((string k, System.Text.Json.Nodes.JsonNode? v) in tpl) if (v is not null) merged[k] = v.GetValue<string>();
            agent.PromptTemplates = merged;
        }
        if (patch["think"]?.GetValue<bool>() is { } think) agent.Think = think;
        if (patch["maxToolCalls"]?.GetValue<int>() is { } cap) agent.MaxToolCalls = cap;
    }

    /// <summary>
    /// Reassigns a live agent to a different server. Resolves the server name to an endpoint
    /// from the current server list. Returns false if the agent or server is not found.
    /// </summary>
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
        // A slot name from the old server has no meaning here — re-resolve against the new one, or
        // fall back to unpinned if it doesn't have a same-named slot.
        agent.Slot = agent.SlotName is { Length: > 0 }
            ? server.Slots.FirstOrDefault(sl => sl.Name.Equals(agent.SlotName, StringComparison.OrdinalIgnoreCase))
            : null;
        agent.Floating = agent.Slot is null;
        agent.Queue = QueueFor(server);
        RecomputeHeldSlots();
        return true;
    }

    /// <summary>Which slots are held: those some live agent names for itself. Every other slot is shared by the floating agents.</summary>
    private void RecomputeHeldSlots()
    {
        foreach (Server server in _servers) lock (server.Held) server.Held.Clear();
        foreach (Agent a in agentMap.Values.Append(talkingAgent).OfType<Agent>().Distinct())
            if (!a.Floating && a is { Server: { } srv, Slot: { } held }) lock (srv.Held) srv.Held.Add(held.Id);
    }

    /// <summary>
    /// Assigns a named slot (on the agent's currently-bound server) to a live agent. Pass null/empty
    /// to unpin. Returns false if the agent is not found; silently unpins if the name doesn't match
    /// any of the bound server's slots (same behaviour as at load time).
    /// </summary>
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
    /// <summary>
    /// Boot all servers that have BootStartup = true, loading their assigned model.
    /// Callers supply the models lookup (from PersistentData) and the path to model files.
    /// </summary>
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

        // Phase 1 — download gate. Ensure EVERY boot server's model files are present before ANY server
        // launches, so no server comes online (and starts serving requests) while another is still
        // downloading. Sequential: on a tight disk, one large download at a time is safer than several
        // at once. A download that genuinely fails drops that server from the launch set and is logged,
        // rather than throwing — one bad model must not take down Core or the other servers.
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

        // Phase 2 — launch every server whose model is now present, in parallel. A per-server guard keeps
        // one failed launch from propagating out and crashing Core; the server is left cleanly offline.
        List<Task> boots = new();
        foreach ((Server server, Model? model) in ready)
            boots.Add(BootOne(server, model));
        await Task.WhenAll(boots);

        dreamOrchestrator?.Start();
        _ = WarmDialogueAsync();
        _ = WarmRecallAsync();
        // Conversations ARI closed on before Engram reached them go into the memory queue.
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

    /// <summary>
    /// Replace the in-memory server list after a config restore.
    /// All servers must already be stopped before calling this.
    /// </summary>
    public void ReplaceServers(IReadOnlyList<Server> servers)
    {
        _servers.Clear();
        _servers.AddRange(servers);
        queues.Clear();
        foreach (Server s in _servers) queues[s] = new LLMQueue();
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

    /// <summary>Reads Dialogue's shared system prompt and tools into its slot right after boot, so the first message of
    /// the session (and every new conversation, which shares that prefix) doesn't spend ~50 s reading it.</summary>
    /// <summary>Threads whose key starts with this are the startup warm-ups: real chats as far as the model is concerned
    /// (so the cached prefix matches), but never listed.</summary>
    internal const string WARMUP_KEY_PREFIX = "warmup-";

    private async Task WarmDialogueAsync()
    {
        if (textingAgent?.Server is not { Status: ServerStatus.Online }) return;
        // A chat's tool list includes the image tools once image generation is ready, and the tool list is part of the
        // shared prefix — so wait for it (bounded) or the warm prefix won't match a real chat's.
        // The module may not even be registered yet at this point, so wait for "ready" rather than "not unready".
        // A plugin's image tools only appear once plugins have started, so wait for either. With neither installed this
        // waits the full two minutes, as before.
        for (int waited = 0; !ToolFactories.ImagesAvailable && waited < 120; waited += 2)
            await Task.Delay(2000);
        await Task.Delay(2000);   // let anything else that comes up with it settle
        await Warm(textingAgent, ThreadPipeline.Dialogue, WARMUP_KEY_PREFIX + "chat");
        if (talkingAgent is not null) await Warm(talkingAgent, ThreadPipeline.Speech, WARMUP_KEY_PREFIX + "voice");
    }

    /// <summary>Reads Recall's opening (its prompt and its tools) into its slot, so the first message of the session doesn't wait for it. Recall runs on its own server, so this doesn't wait for Dialogue's warm-up.</summary>
    private async Task WarmRecallAsync()
    {
        if (graphPipeline is null || Engram.ReadStoredUserName() is not { } owner) return;
        try { await graphPipeline.WarmRecallAsync(owner); }
        catch (Exception ex) { logger.LogWarning(ex, "Warming Recall's opening failed; the first message will read it instead."); }
    }

    private async Task Warm(Agent agent, ThreadPipeline type, string key)
    {
        try
        {
            Thread thread = GetOrCreateThread(type, key);
            // An owner's chat: its tool list (part of the shared prefix) must match what real chats are given.
            thread.IsAdminChat     = true;
            thread.HasMemoryAccess = true;
            ToolFactories.SyncPinned(thread);   // same as ThreadsController does for every owner message
            await agent.Prompt(thread, ".", new PromptOptions { Username = "ARI", WarmOnly = true });
        }
        catch (Exception ex) { logger.LogWarning(ex, "Warming {Agent}'s shared prompt failed; the first message will read it instead.", agent.Name); }
        finally { threads.TryRemove(key, out _); }
    }

    public async Task RestartAllServersAsync()
    {
        await StopAllServersAsync();
        await StartServersAsync(_allModels, _modelsPath);
    }

    private const int BRAIN_CHECK_MINUTES = 5;
    private CancellationTokenSource? brainWatchCts;

    /// <summary>Every few minutes, re-index the brain if its files changed since the last index, so edits made
    /// outside ARI (an SMB share, a git pull) take effect without a restart.</summary>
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

    /// <summary>DevMode never touches the real brain. Engram and everything else still run in full, but against a throwaway copy of it made fresh at
    /// every start (<c>Brain.devrun</c> beside the real one), so you can read exactly what she tried to remember without any of it being kept.</summary>
    private BrainConfig? realBrainConfig;
    private readonly object devModeLock = new();

    /// <summary>Turns Dev Mode on or off while running. On: a fresh throwaway copy of the brain is made and everything points at it. Off: the
    /// real brain is loaded again. Either way the index is rebuilt for the brain now in use. Does nothing if the brain module is disabled.</summary>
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
        // only ever our own ".devrun" folder
        if (Directory.Exists(Paths.PersistedThreadsDev))
            Directory.Delete(Paths.PersistedThreadsDev, recursive: true);
    }

    private string PrepareDevSandbox(BrainConfig config)
    {
        string real = Path.GetFullPath(config.VaultPath.Length > 0 ? config.VaultPath : Paths.Brain);
        string sandbox = real.TrimEnd(Path.DirectorySeparatorChar) + ".devrun";
        // ARI_DEVRUN_KEEP=1 carries the last run's throwaway brain over instead of copying the real one again (for long Engram runs).
        if (Environment.GetEnvironmentVariable("ARI_DEVRUN_KEEP") == "1" && Directory.Exists(sandbox))
        {
            logger.LogWarning("DevMode: keeping last run's throwaway brain at {Sandbox} (ARI_DEVRUN_KEEP=1); your real brain at {Real} is untouched.", sandbox, real);
            return sandbox;
        }
        // only ever our own ".devrun" copy
        if (Directory.Exists(sandbox))
            Directory.Delete(sandbox, recursive: true);
        if (Directory.Exists(real))
            CopyDirectory(real, sandbox);
        logger.LogWarning("DevMode: the brain for this run is a throwaway copy at {Sandbox}. Engram runs in full and its notes are written there; your real brain at {Real} is untouched.", sandbox, real);
        return sandbox;
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.GetDirectories(from))
            // the index is rebuilt
            if (Path.GetFileName(dir) != ".ari")
                CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    public void Dispose()
    {
        Channels.Dispose();
        dreamOrchestrator?.Dispose();
        brainWatchCts?.Cancel();
        brainWatchCts?.Dispose();
        // No sweep here: one takes minutes and ARI.Console ends the process seconds after asking it to close. Saved conversations
        // keep their sweep mark and are finished on the next start (Engram.SweepSavedAsync).
        engram?.Dispose();
        foreach (Server server in _servers)
            server.Dispose();
    }
    /// ##########################


    /// ##########################
    ///     Brain backups
    /// ##########################
    public bool BrainAvailable => Brain.Ready;
    /// <summary>Queues a job for Engram to reshape the brain (all of it, or the named notes) the next time ARI is idle.</summary>
    public string QueueBrainRework(IReadOnlyList<string>? scope, string? instructions) =>
        Brain.Ready ? $"Queued {Engram.QueueRework(scope, instructions)}; Engram starts on it the next time ARI is idle." : "Brain is not available.";

    /// <summary>Rework jobs waiting or in progress.</summary>
    public int QueuedBrainReworks => Engram.QueuedReworks().Count;

    public string BackupBrain()                   => Brain.Ready ? BrainBackup.Backup()            : "Brain is not available.";
    public List<BackupSummary> ListBrainBackups() => Brain.Ready ? BrainBackup.ListBackups() : new List<BackupSummary>();
    public string RestoreBrainBackup(string file) => Brain.Ready ? BrainBackup.RestoreBackup(file) : "Brain is not available.";
    /// ##########################


    /// ##########################
    ///     Prompting
    /// ##########################
    /// <summary>
    /// Pins a thread to a specific pipeline, overriding the default routing. Honoured by <see cref="Route"/>
    /// on every send — including threads that already have history — so re-pinning flips the thread to
    /// the new pipeline on the next message (carrying history via <see cref="Recategorise"/>). Used both
    /// for explicit selection at thread creation and for switching a live thread from the UI.
    /// </summary>
    public void ForcePipeline(string threadKey, ThreadPipeline pipeline)
    {
        forcedPipelines[threadKey] = pipeline;
        GetOrCreateThread(pipeline, threadKey);
    }

    /// <summary>Pre-marks a thread to run through the Code pipeline. Thin wrapper over <see cref="ForcePipeline"/>.</summary>
    public void ForceCodeThread(string threadKey) => ForcePipeline(threadKey, ThreadPipeline.Code);

    /// <summary>Binds a ServerFs project onto a thread immediately — called synchronously by bind_project
    /// so the model can use filesystem_tools THIS turn instead of waiting for the next message. No-op for
    /// RemoteFs projects — their files aren't on this server's disk.</summary>
    public void BindProjectContext(string threadKey, string? rootPath, bool isVault, string? projectName = null)
    {
        if (!Threads.TryGetValue(threadKey, out Thread? thread) || rootPath is null)
            return;

        // The brain vault is accessed only through memory_tools — never via the generic filesystem.
        // If a project somehow points at the vault root, silently no-op the bind so write_file / edit_file
        // never get registered over it on a non-memory thread.
        if (Brain.Ready &&
            string.Equals(Path.GetFullPath(rootPath), Path.GetFullPath(Brain.VaultRoot),
                          StringComparison.OrdinalIgnoreCase))
            return;

        thread.FilesystemRoot  = rootPath;
        thread.ProjectName     = projectName ?? thread.ProjectName;
        thread.IsBrainVault = isVault;
        thread.Ct           = CancellationToken.None;
    }

    /// <summary>Takes a thread off its project: no project folder, no project name. Its filesystem tools find no root and refuse.</summary>
    public void UnbindProjectContext(string threadKey)
    {
        if (!Threads.TryGetValue(threadKey, out Thread? thread))
            return;
        thread.FilesystemRoot = null;
        thread.ProjectName    = null;
        thread.IsBrainVault   = false;
    }

    /// <summary>Engram gate on entry to dormant — the ONLY point at which a thread earns the right to be
    /// deleted. Runs a sweep for Dialogue/Speech/Code threads that carry user messages and aren't already
    /// processed; otherwise (an unanswered proactive with nothing to learn) marks the
    /// thread processed so its deletion timer may proceed. RunEngram sets EngramProcessed on success; if
    /// it can't run (disabled / a concurrent sweep holds the lock) the flag stays false and the thread's
    /// delete-retry poll tries again.</summary>
    /// ##########################


    /// ##########################
    ///     Engram while idle
    /// ##########################
    // Memory never holds up a conversation: each sweep trigger only queues a snapshot (see Engram.TakeSnapshot), and the queue is
    // worked through here, oldest first, only while she is idle — nothing generating, and either no conversation active or ten
    // minutes with no prompts, replies or typing. A snapshot already being swept when she gets busy again is finished; the next waits.

    // While nothing else is happening, the Reflector reads its own recent corrections and leaves suggestions for the owner to approve.
    private async Task ReflectionProposalLoop()
    {
        DateTime lastBusy = DateTime.UtcNow;
        while (true)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(10));
                if (!IsIdle)
                {
                    lastBusy = DateTime.UtcNow;
                    continue;
                }
                if (DateTime.UtcNow - lastBusy < TimeSpan.FromMinutes(2) || Reflector.Current is not { } reflector) continue;
                // The brain's own tidy-up suggestions, a few at a time.
                try { int n = await BrainCuration.Suggest(reflector, 3, CancellationToken.None); if (n > 0) logger.LogInformation("[BrainCuration] left {N} suggestion(s) for the brain.", n); }
                catch (Exception ex) { logger.LogWarning("[BrainCuration] suggestion pass failed: {Err}", ex.Message); }
                List<string> lines = ReflectionProposals.Unanalysed(8, out int total);
                if (lines.Count == 0)
                    continue;
                List<ReflectionProposal> found = await reflector.Propose(lines, CancellationToken.None);
                ReflectionProposals.Add(found);
                ReflectionProposals.MarkAnalysed(total);
                if (found.Count > 0) logger.LogInformation("[Reflector] left {N} suggestion(s) for review.", found.Count);
            }
            catch (Exception ex) { logger.LogWarning("[Reflector] suggestion pass failed: {Err}", ex.Message); }
        }
    }

    private static readonly TimeSpan memoryQueueIdle = TimeSpan.FromMinutes(10);
    private DateTime lastActivity = DateTime.UtcNow;

    /// <summary>Nothing generating, and no conversation active or none for <see cref="MemoryQueueIdle"/>.</summary>
    private bool IdleForMemory()
    {
        if (!IsIdle)
        {
            lastActivity = DateTime.UtcNow;
            return false;
        }
        bool anyActive = threads.Values.Any(t => !t.Internal && t.State is ThreadState.Active or ThreadState.Streaming);
        return !anyActive || DateTime.UtcNow - lastActivity >= memoryQueueIdle;
    }

    private async Task MemoryQueueLoop()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            try
            {
                if (!IdleForMemory() || engram is not { IsEnabled: true } e) continue;
                if (Engram.QueuedSnapshots().FirstOrDefault() is not { } file)
                {
                    // Nothing from conversations waiting: Engram's other inputs get the idle time.
                    // Then saved chat logs being read again, then jobs to reshape the brain.
                    if (Engram.QueuedReplays().FirstOrDefault() is { } replay) { if (!await e.RunReplay(replay, IdleForMemory)) await Task.Delay(TimeSpan.FromMinutes(1)); }
                    else if (Engram.QueuedReworks().FirstOrDefault() is { } job && !await e.RunRework(job, IdleForMemory))
                        await Task.Delay(TimeSpan.FromMinutes(1));
                    continue;
                }
                (string key, string trigger) = Engram.SnapshotInfo(file);
                bool done = true;
                await SweepOrHandOff(key, trigger, async () => done = await e.SweepSnapshot(file));
                // a plugin took the sweep
                if (File.Exists(file) && done)
                    Engram.DropSnapshot(file);
                // A snapshot the model couldn't answer for stays first in line; give the server a minute before trying it again.
                if (!done) await Task.Delay(TimeSpan.FromMinutes(1));
            }
            catch (Exception ex) { logger.LogWarning("[Idle] memory queue: {Err}", ex.Message); await Task.Delay(TimeSpan.FromMinutes(1)); }
        }
    }

    /// <summary>A memory sweep: a plugin that replaces sweeps takes it, otherwise Engram runs. The add-on sweep hooks fire either way.</summary>
    private async Task SweepOrHandOff(string key, string trigger, Func<Task> engramSweep)
    {
        HookSweep sweep = new(key, trigger);
        if (await PluginHooks.TakeMemorySweep(sweep) is { } taker) logger.LogInformation("[Idle] Plugin {Plugin} handled the memory sweep of {Key} instead of Engram.", taker, key);
        else await engramSweep();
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

    /// <summary>Manually close a thread (close-thread button): remove it from the UI, queue a snapshot of what Engram hasn't
    /// seen yet (swept later, while she is idle), then delete it.</summary>
    public Task<bool> CloseThreadAsync(string threadKey)
    {
        if (!threads.TryGetValue(threadKey, out Thread? thread))
            return Task.FromResult(false);

        Cancel(threadKey);   // stop any active send before we sweep + delete

        // 1) Clear it from the UI now.
        Broadcast(new AppEvent("threadDeleted", threadKey) { OwnerId = thread.OwnerId });

        // 2) Queue what it said for memory before deletion (honours the no-delete-before-Engram rule).
        if (engram is not null && !thread.Internal && thread.HasUserMessages)
        {
            if (thread.Pipeline is ThreadPipeline.Dialogue or ThreadPipeline.Speech or ThreadPipeline.Code)
            {
                try { engram.TakeSnapshot(thread, "closed"); }
                catch (Exception ex) { logger.LogWarning("[Close] Engram snapshot failed for {Key}: {Err}", threadKey, ex.Message); }
            }
        }

        // 3) Delete for real (fires Deleted → registry removal + a final threadDeleted broadcast).
        thread.Delete();
        return Task.FromResult(true);
    }

    /// <summary>Whether a conversational-awareness gate is available.</summary>
    public bool AwarenessAvailable => awareness is not null;

    /// <summary>
    /// Fast gate for the Speech pipeline: is this transcript addressed to Ari, or background talk?
    /// Returns true (addressed) when no gate is configured or on error, so nothing is silently dropped.
    /// </summary>
    public async Task<bool> EvaluateAwareness(string transcript, string? context = null, CancellationToken ct = default)
    {
        if (awareness is null || string.IsNullOrWhiteSpace(transcript))
            return true;
        try
        {
            // No outer acquire — awareness.IsAddressed -> Agent.Prompt already acquires this agent's
            // queue itself, per step. An outer acquire here would deadlock the same way Route's did.
            return await awareness.IsAddressed(transcript, context, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { logger.LogWarning(ex, "[Awareness] evaluation failed; assuming addressed."); return true; }
    }

    /// <summary>
    /// Fast gate for text chat: given recent thread history and a new message, should Ari respond?
    /// Returns true when no gate is configured or on error.
    /// </summary>
    public async Task<bool> EvaluateTextAwareness(string threadKey, string latestMessage, CancellationToken ct = default)
    {
        if (awareness is null || string.IsNullOrWhiteSpace(latestMessage))
            return true;
        try
        {
            List<ThreadMessage> recent = threads.TryGetValue(threadKey, out Thread? thread)
                ? thread.GetChatHistory(maxMessages: 10)
                : [];
            // No outer acquire — same reasoning as EvaluateAwareness above.
            return await awareness.ShouldRespond(recent, latestMessage, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { logger.LogWarning(ex, "[Awareness] text evaluation failed; assuming addressed."); return true; }
    }

    public Task<string> Prompt(string threadKey, string prompt, string username, string? platformContext = null, List<Attachment>? messageAttachments = null, InferencePriority priority = InferencePriority.Normal)
    {
        wakeStreak.TryRemove(threadKey, out _);
        unreadNotifier?.Read(threadKey);   // replying means they've read it
        return RouteThenWake(threadKey, prompt, username, platformContext, null, CancellationToken.None, messageAttachments, priority: priority);
    }

    public Task<string> PromptStreaming(string threadKey, string prompt, string username, string? platformContext, Func<string, Task> onDelta, CancellationToken ct = default, List<Attachment>? messageAttachments = null, string? localPath = null, InferencePriority priority = InferencePriority.Normal, SpeechSteeringContext? steering = null, Func<string, Task>? onTextDelta = null)
    {
        wakeStreak.TryRemove(threadKey, out _);
        return RouteThenWake(threadKey, prompt, username, platformContext, onDelta, ct, messageAttachments, localPath, priority, steering, onTextDelta);
    }

    // A report can land in the gap between a turn's last step and its end; checking once the turn is over means it
    // still wakes the thread instead of waiting for the next message.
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
    /// <summary>A woken thread's reply, for its platform to deliver (the Discord module posts it in the channel or
    /// DM; the app already shows it). Args: thread key, reply.</summary>
    public event Action<string, string>? ThreadWoke;

    /// <summary>Author of the message a woken turn answers. The app draws these as a report chip, not a user message.</summary>
    public const string REPORT_AUTHOR = "Report";

    private const int MAX_WAKES_WITHOUT_USER = 5;
    private readonly ConcurrentDictionary<string, int> wakeStreak = new();
    private readonly ConcurrentDictionary<string, byte> waking = new();

    /// <summary>Starts a turn on an idle thread that has reports from its sub-threads or subagent results waiting.
    /// Capped at <see cref="MaxWakesWithoutUser"/> woken turns in a row that start new background work without a user
    /// message, so a woken turn can't keep starting work that wakes it again. A wake that only takes in results (and
    /// starts nothing) doesn't count: one request for several pictures wakes her once per picture.</summary>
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

        if (wakeStreak.AddOrUpdate(threadKey, 1, (_, n) => n + 1) > MAX_WAKES_WITHOUT_USER)
        {
            waking.TryRemove(threadKey, out _);
            logger.LogWarning("[Wake] ({Thread}) not woken: {Max} wakes in a row without a user message. Reports wait for the next one.", threadKey, MAX_WAKES_WITHOUT_USER);
            return;
        }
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
            int startedBefore = AsyncToolJobs.StartedCount(threadKey) + SubagentManager.StartedCount(threadKey);
            // The thread's own platform context keeps its privacy as it was (a non-Master DM stays guarded).
            reply = await Route(threadKey, prompt, REPORT_AUTHOR, thread.PlatformContext, null, CancellationToken.None);
            if (AsyncToolJobs.StartedCount(threadKey) + SubagentManager.StartedCount(threadKey) == startedBefore)
                wakeStreak.AddOrUpdate(threadKey, 0, (_, n) => Math.Max(0, n - 1));
        }
        catch (OperationCanceledException) { return; }   // the user sent a message mid-wake; it carries on from there
        catch (Exception ex) { logger.LogWarning(ex, "[Wake] ({Thread}) failed: {Err}", threadKey, ex.Message); return; }
        finally { waking.TryRemove(threadKey, out _); }

        ThreadWoke?.Invoke(threadKey, reply);
        WakeIfPending(threadKey);
    }

    private async Task<string> Route(string threadKey, string prompt, string username, string? platformContext, Func<string, Task>? onDelta, CancellationToken externalCt, List<Attachment>? messageAttachments = null, string? localPath = null, InferencePriority priority = InferencePriority.Normal, SpeechSteeringContext? steering = null, Func<string, Task>? onTextDelta = null)
    {
        if (textingAgent is null)
            throw new ModelNotFoundException("Dialogue model is not loaded or is not enabled.");

        // New prompt arrived mid-processing — cancel the previous one
        if (IsThreadProcessing(threadKey))
            Interrupt(threadKey);

        // Cancel any in-flight dream immediately so it doesn't compete with this live prompt.
        dreamOrchestrator?.NotifyUserActivity();

        // No outer acquire here — this pipeline calls into Memory's own Prompt (a separate agent,
        // separate per-step acquisition) before the primary agent's own Prompt call. Holding a queue
        // slot across both would deadlock the moment either of them tried to acquire it themselves.
        // Each agent's own Agent.Prompt loop acquires its bound server's queue per step; that's the
        // only place a slot is ever held.

        // create a cancellation token in case this prompt needs cancelling later
        CancellationTokenSource cts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalCt)
            : new CancellationTokenSource();
        processingThreads[threadKey] = cts;
        NotifyWatchers(threadKey);   // push "prefilling" snapshot immediately so the watch client doesn't wait for the first delta

        // Conversations on chat services always use Dialogue.
        if (threads.TryGetValue(threadKey, out Thread? channelThread) && channelThread.Medium == ThreadMedium.Channel)
        {
            Thread dlgThread = GetOrCreateThread(ThreadPipeline.Dialogue, threadKey, platformContext);
            return await graphPipeline!.ExecuteAsync(dlgThread, threadKey, prompt, username, platformContext, onDelta, cts, messageAttachments);
        }

        // No more classifier. Routing is deterministic: an explicit pin (UI selection, or a bound
        // Repository project — see ChatController.ForceCodeThread) wins outright; a thread that
        // already has history keeps whatever pipeline it's already on; anything else is Dialogue —
        // she's multi-purpose by default (list_tools/request_tools cover ad hoc code work), and only
        // a genuinely bound Repository project switches the pipeline, same as switching from Claude
        // to Claude Code.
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

        // Voice and typing can share one conversation: a spoken turn (it streams text to the speaker) is answered by the
        // talking agent, a typed one by Dialogue, whichever the thread was last.
        if (agent is not "Code")
            agent = onTextDelta is not null ? "Speech" : agent == "Speech" ? "Dialogue" : agent;

        switch (agent)
        {
            case "Code":
            {
                Thread codeThread = Recategorise(ThreadPipeline.Code, threadKey, platformContext);
        // The reply carries on, so the conversation is still replying: a message sent now folds into the Coder's turn
        // instead of being refused as if Ari were idle.
        codeThread.OnUserSend();
                return await (codePipeline ?? (Pipeline)graphPipeline!).ExecuteAsync(codeThread, threadKey, prompt, username, platformContext, onDelta, cts, messageAttachments, localPath);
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

    /// <summary>Second half of a dialogue→coder handoff (<see cref="SwitchPipeline"/>): the dialogue turn has finished
    /// (she told the user she's passing it along), so move the thread onto the Code pipeline — history and bound
    /// project carried by <see cref="Recategorise"/> — and run the request there as an internal prompt. Returns null
    /// when there is no Code pipeline, so the caller keeps the dialogue reply.</summary>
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

        // A switch asked for on its own ("move me to code") carries no task: without saying so the Coder deliberates
        // for minutes over what it is meant to do. Tell it plainly to check for a task and, if none, just say it's here.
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
    /// <summary>Commands anyone signed in may run. Everything else reaches the Master's brain or the whole system
    /// (/purge notes, /engram, /refactor, /brain backup), so a command is Master-only unless it is listed here.</summary>
    private static readonly string[] commandsForAnyone = ["/code", "/uncode"];

    /// <param name="isMaster">Whether the caller is the Master. Callers decide that from their own login (the chat API)
    /// or identity (Discord); the gate is here so no entry point can forget it.</param>
    public async Task<string?> HandleCommand(string? threadKey, string input, bool isMaster)
    {
        if (!isMaster && !commandsForAnyone.Contains(input.Trim().ToLowerInvariant()))
            return "That command is only for the Master.";

        // Show the input straight away to acknowledge the command, then run it.
        if (threadKey is not null && threads.TryGetValue(threadKey, out Thread? cmdThreadPre))
            cmdThreadPre.AddItem(new CommandInput { Input = input, Timestamp = DateTime.Now });

        string trimmed = input.Trim().ToLowerInvariant();

        string? result;
        if (trimmed == "/code" || trimmed == "/uncode")
        {
            // handle thread migration to new agent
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
            if (result is not null) cmdThread.AddItem(new CommandResponse { Response = result, Timestamp = DateTime.Now });
            else                    cmdThread.DropLastCommandInput();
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

    /// <summary>Fired when a thread is bound to a project — including a server-initiated bind via the
    /// bind_project tool, not just the UI's own click-to-open path. Lets a client that already has this
    /// thread open converge onto the same state a manual project-select would have produced (dropdown,
    /// file tree, tool socket) without the user needing to reopen the thread.</summary>
    public void BroadcastThreadBound(string threadKey, string projectId)
        => Broadcast(new AppEvent("threadBound", threadKey, projectId));

    /// <summary>Subscribe to the global event stream. Dispose the returned handle to unsubscribe.</summary>
    public IDisposable Subscribe(Channel<AppEvent> channel)
    {
        Guid id = Guid.NewGuid();
        globalSubscribers[id] = channel;
        return new SubscriberHandle(globalSubscribers, id, channel);
    }

    // Kept for the per-thread debug-panel watch endpoint — translates global events into a bool? signal.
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
    /// <summary>
    /// Real-time snapshot of every LLM call currently streaming across all agents.
    /// Used by the control panel to show a live token counter while a response is generating.
    /// </summary>
    public IReadOnlyList<LiveCallInfo> LiveCalls()
    {
        List<LiveCallInfo> result = new(liveCalls.Values);
        result.AddRange(threads.Values.Where(t => t.Internal).Select(t => t.LiveCall).Where(l => l is not null)!);
        return result;
    }

    /// <summary>
    /// Historical log of every completed LLM call across all agents, ordered by time.
    /// Used by the control panel to render the token usage graph.
    /// </summary>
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
        threadWatchers.AddOrUpdate(threadKey, 1, (_, n) => n + 1);
        unreadNotifier?.Read(threadKey);   // opening a thread is reading it
        int released = 0;
        void Release()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
                return;
            threadWatchers.AddOrUpdate(threadKey, 0, (_, n) => Math.Max(0, n - 1));
        }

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
            Release();
        });
        return new ActionOnDispose(() => { handle.Dispose(); Release(); });
    }

    /// <summary>Whether at least one client currently has <paramref name="threadKey"/> open as its active
    /// view. Used to decide whether a completed response needs a push notification instead.</summary>
    public bool HasWatchers(string threadKey) => threadWatchers.TryGetValue(threadKey, out int n) && n > 0;

    private sealed class ActionOnDispose(Action onDispose) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                onDispose();
        }
    }

    public bool IsThreadProcessing(string threadKey) => processingThreads.ContainsKey(threadKey);

    /// <summary>Tells watchers a thread's rendered history changed for a reason outside a turn — currently
    /// a persona proposal being approved or rejected, which repaints its card without the model running.</summary>
    public void NotifyThreadUpdated(string threadKey)
    {
        if (threads.TryGetValue(threadKey, out Thread? thread))
            thread.RaiseUpdated();
    }

    public bool IsEngramSweeping(string threadKey) => engram?.IsSaving(threadKey) ?? false;

    /// <summary>A reply is held back until Engram finishes saving this chat.</summary>

    /// <summary>How many completed exchanges an active thread accumulates before Engram sweeps it
    /// mid-conversation. 0 = interval sweeping disabled (dormant/close remain the only triggers).</summary>
    public int GetEngramTurnInterval() => engram?.TurnsBeforeSweep ?? 0;

    /// <summary>Live update, no restart needed — takes effect on the very next completed exchange.</summary>
    public void SetEngramTurnInterval(int turns)
    {
        if (engram is not null)
            engram.TurnsBeforeSweep = Math.Max(0, turns);
    }

    // Test-only passthrough — see Engram.DebugExtractOnly.
    public async Task<List<(string Entity, bool IsNew, string Excerpt, bool Sensitive)>> DebugExtractOnly(string threadKey)
        => engram is null ? new() : await engram.DebugExtractOnly(threadKey);

    public ThreadPhase GetThreadPhase(string threadKey) => threadPhases.TryGetValue(threadKey, out ThreadPhase p) ? p : ThreadPhase.Idle;

    // Idle = no thread is currently being processed. Read statically via Activity.IsIdle(); background
    // work (Dream) runs only while this holds, and yields the moment Ari is busy.
    public bool IsIdle => processingThreads.IsEmpty;

    /// <summary>Nothing is waiting to be saved to the brain (see Engram.HasWork). Dreams don't count.</summary>
    public bool MemoryQueueEmpty => engram is null || !engram.HasWork;

    /// <summary>Sets the persona a conversation speaks in. False if there is no such conversation.</summary>
    public bool SetThreadPersona(string threadKey, string personaId)
    {
        if (!threads.TryGetValue(threadKey, out Thread? thread))
        {
            // The app makes a conversation's key before its first message; the choice waits for the conversation to exist.
            pendingPersonas[threadKey] = personaId;
            return true;
        }
        thread.PersonaId = personaId;
        return true;
    }

    private readonly ConcurrentDictionary<string, string> pendingPersonas = new();

    // Ari is "active" whenever any visible (non-Internal) thread is in a state the user can see in the
    // sidebar and is not yet fully settled — Unread (proactive awaiting first reply), Active, Streaming,
    // or Inactive (response window open). Only Dormant and Deleted are settled enough to dream through.
    public bool ConversationActive =>
        threads.Values.Any(t => !t.Internal &&
            t.State is ThreadState.Unread or ThreadState.Active or ThreadState.Streaming or ThreadState.Inactive);

    // Canonical persistent-data location. Only needed by the manual /brainscan and /proactive commands
    // (which don't receive it from ARI.Core) and by the dreaming state below.
    private static string PersistentDataDir => Paths.PersistentData;
    /// ##########################


    /// ##########################
    ///     Dreaming on/off
    /// ##########################
    // Runtime-editable from the control panel; persisted here now that there is no Scheduler module
    // to hold it. A null/missing file means "off" — dreaming is opt-in.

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

    // The scheduled walk is deliberately short: 10 seeds per run, then it reschedules. Ordering by
    // LastRefactored (oldest first) means each run advances to notes the previous runs never reached.

    /// <summary>
    /// Creates a fresh, Master-facing Dialogue thread whose history is a single assistant message — Ari
    /// speaking first (e.g. a Dream wake). Returns the thread key. The thread is registered like any web
    /// thread (fires the newThread event), so it appears in the sidebar and the Master's reply lands with
    /// the opener in history. Every call rings the Master's phone with a Web Push notification — an
    /// agent-initiated message the Master never prompted for is exactly the case a push exists for.
    /// </summary>
    /// <summary>Records a message ARI sent outside a normal reply (discord_dm_user) as a finished response in a
    /// conversation's thread, creating the thread if needed. <paramref name="platformContext"/> only applies to a
    /// new thread.</summary>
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

    /// <summary>The thread for a conversation another thread opened (discord_dm_user), creating it if needed.</summary>
    internal Thread ConversationThread(string threadKey) => GetOrCreateThread(ThreadPipeline.Dialogue, threadKey);

    internal bool HasThread(string threadKey) =>
        threads.TryGetValue(threadKey, out Thread? t) && t.State != ThreadState.Deleted;

    /// <summary>Closes a thread once its current turn has finished, for a conversation that closes itself.</summary>
    internal void CloseThreadWhenIdle(string threadKey) => _ = Task.Run(async () =>
    {
        while (IsThreadProcessing(threadKey)) await Task.Delay(500);
        await CloseThreadAsync(threadKey);
    });

    public string CreateProactiveDialogueThread(string assistantText, string? title = null, string? dreamContext = null)
    {
        string threadKey = $"web-{Guid.NewGuid():N}";
        Thread thread = GetOrCreateThread(ThreadPipeline.Dialogue, threadKey,
            platformContext: string.IsNullOrWhiteSpace(dreamContext) ? null : dreamContext);
        if (!string.IsNullOrWhiteSpace(title))
            thread.Title = title;
        // A dream or reminder is Ari reaching out to her Master, so the thread is theirs — and so is the push.
        thread.OwnerId = Shared.MasterUserId;
        thread.AddItem(new Response
        {
            Content   = ContentBlock.Parse(assistantText),
            Timestamp = DateTime.Now,
            State     = State.Complete,
            IsVisible = true,
        });
        thread.StartUnread();   // proactive opener: await the user's reply, else unread → dormant → deleted

        // Like any reply, it rings the phone only if it is still unread two minutes from now (a failed push must not lose the thread).
        PushIfUnwatched(thread, threadKey);

        return threadKey;
    }

    /// <summary>Runs a due calendar reminder through a real agent turn, then delivers it exactly like a
    /// Dream wake: the turn itself happens on a throwaway internal thread (so its Prompt/Context never
    /// show up as a fake user message), and only the finished reply becomes the Master-facing proactive
    /// thread — see CreateProactiveDialogueThread.</summary>
    public async Task FireReminderAsync(string prompt, string context, string title, CancellationToken ct = default)
    {
        if (graphPipeline is null)
            throw new ModelNotFoundException("Dialogue model is not loaded or is not enabled.");

        (context, string? fromThread) = UntagReminderThread(context);
        string scratchKey = $"reminder-scratch-{Guid.NewGuid():N}";
        Thread scratch = new Thread(ThreadPipeline.Dialogue, scratchKey, context) { Internal = true };
        threads[scratchKey] = scratch;

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string reply;
        try
        {
            reply = await graphPipeline.ExecuteAsync(scratch, scratchKey, ReminderBrief(prompt, title), "reminder", context, onDelta: null, cts);
        }
        finally
        {
            threads.TryRemove(scratchKey, out _);
        }

        // A reminder set in a conversation answers in that conversation while it is still open; otherwise it opens its own thread.
        if (fromThread is not null && threads.TryGetValue(fromThread, out Thread? origin) && origin.State is not (ThreadState.Deleted or ThreadState.Dormant))
        {
            origin.AddItem(new Response { Content = ContentBlock.Parse(reply), Timestamp = DateTime.Now, State = State.Complete, IsVisible = true });
            origin.StartUnread();
            Broadcast(new AppEvent("threadUpdated", fromThread));        // an open window shows it at once
            Broadcast(new AppEvent("streamingFinished", fromThread));    // and marks it unread / chimes like any finished reply
            PushIfUnwatched(origin, fromThread);
            logger.LogInformation("[Reminder] '{Title}' answered in the conversation it was set in ({Key}).", title, fromThread);
            return;
        }
        CreateProactiveDialogueThread(reply, title, context);
    }

    /// <summary>A reminder's text is a note left earlier, often written as a to-do ("ask him whether…"). On its own it reads
    /// as a job to carry out, so every fired reminder says what it is and what this turn is for: a message to the owner.</summary>
    internal static string ReminderBrief(string note, string title) =>
        $"A reminder you set earlier is due now (\"{title}\"). Your note for this moment:\n\n{note.Trim()}\n\n" +
        "Write the message to send to the owner now, in your own voice. Say what the note says to say and ask what it says to ask. " +
        "The note is about this message: don't carry out a task it describes (contacting someone, looking something up, " +
        "changing anything) unless it plainly tells you to do that now. Reply with the message itself, never a tool call written as text.";

    private static readonly Regex reminderThreadTag = new(@"\n?\[from thread: (?<key>[^\]\s]+)\]", RegexOptions.Compiled);
    internal static string TagReminderThread(string? context, string threadKey) => (context ?? "").TrimEnd() + $"\n[from thread: {threadKey}]";
    private static (string Context, string? ThreadKey) UntagReminderThread(string context)
    {
        Match m = reminderThreadTag.Match(context);
        return m.Success ? (reminderThreadTag.Replace(context, "").Trim(), m.Groups["key"].Value) : (context, null);
    }

    private async Task SendProactivePush(string body, string threadKey, string? ownerId)
    {
        try { await (Modules.WebPush?.SendPushNotification(body, url: $"/?thread={threadKey}", title: "Ari", ownerUserId: ownerId, tag: $"ari-{threadKey}") ?? Task.CompletedTask); }
        catch (Exception ex) { logger.LogWarning("[Push] notification failed for thread '{Key}': {Msg}", threadKey, ex.Message); }
    }

    /// <summary>A reply nobody was watching is the case a push exists for, but not at once: someone may be about to look. If the thread is
    /// still unread two minutes after the first unread reply, its owner's devices (and only theirs) get one notification; tapping it
    /// opens the thread. Voice, background and ownerless threads never ring the phone. See <see cref="UnreadNotifier"/>.</summary>
    private void PushIfUnwatched(Thread thread, string threadKey)
    {
        if (thread.Internal || thread.OwnerId is null || thread.Pipeline is not (ThreadPipeline.Dialogue or ThreadPipeline.Code))
            return;
        unreadNotifier ??= new UnreadNotifier(TimeSpan.FromMinutes(2), HasWatchers,
            key => threads.TryGetValue(key, out Thread? t)
                ? (t.OwnerId, t.History.OfType<Response>().LastOrDefault(r => r.State == State.Complete)?.ContextText)
                : null,
            (key, text, owner) => SendProactivePush(text, key, owner));
        unreadNotifier.ReplyFinished(threadKey, thread.OwnerId);
    }

    public void NotifyTyping(string threadKey)
    {
        lastActivity = DateTime.UtcNow;
        if (threads.TryGetValue(threadKey, out Thread? t))
            t.OnUserTyping();
    }

    /// <summary>Returns the Code thread for a given key, creating it if needed, for tool registration.</summary>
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
    // An expired conversation lives only in its saved file (see PersistedThreads); a live one lives only in memory.

    public sealed record PersistedThreadInfo(string Key, string? OwnerId, string? Title, string? CustomTitle, string Pipeline, DateTime LastMessageAt);

    /// <summary>Saved threads that are not currently live, newest first. Empty when the setting is off.</summary>
    public IReadOnlyList<PersistedThreadInfo> ListPersistedThreads() =>
        !UserSettings.PersistedThreads.Enabled
            ? []
            : PersistedThreads.ListMeta().Where(m => !threads.ContainsKey(m.Key))
                .Select(m => new PersistedThreadInfo(m.Key, m.OwnerId, m.Title, m.CustomTitle, m.Pipeline, m.LastMessageAt)).ToList();

    public PersistedThreadInfo? GetPersistedInfo(string key) =>
        UserSettings.PersistedThreads.Enabled && PersistedThreads.ReadMeta(key) is { } m
            ? new PersistedThreadInfo(m.Key, m.OwnerId, m.Title, m.CustomTitle, m.Pipeline, m.LastMessageAt)
            : null;

    /// <summary>How many saved conversations exist and how much disk they use (bytes).</summary>
    public (int Count, long Bytes) PersistedStats() =>
        UserSettings.PersistedThreads.Enabled ? PersistedThreads.Stats() : (0, 0);
    /// <summary>A saved thread rebuilt for viewing only — never registered, so it has no timers and no hooks.</summary>
    public Thread? LoadPersistedForView(string key)
    {
        if (!UserSettings.PersistedThreads.Enabled || !PersistedThreads.Exists(key))
            return null;
        Thread view = new(ThreadPipeline.Dialogue, key);
        return PersistedThreads.Restore(key, view) ? view : null;
    }

    /// <summary>Brings a saved thread back to life: registered like any other, with its history, context window and owner
    /// restored. Engram is told how far it had swept when the thread was saved, so only the rest is swept.</summary>
    public Thread? ReopenPersisted(string key)
    {
        if (threads.TryGetValue(key, out Thread? live))
            return live;
        if (!UserSettings.PersistedThreads.Enabled || !PersistedThreads.Exists(key))
            return null;

        // Reopen on the pipeline it was saved on, so a coding conversation comes back to the Coder.
        ThreadPipeline pipeline = Enum.TryParse(PersistedThreads.ReadMeta(key)?.Pipeline, out ThreadPipeline saved)
                                  && saved is ThreadPipeline.Code && codeArchitect is not null ? ThreadPipeline.Code : ThreadPipeline.Dialogue;
        Thread thread = GetOrCreateThread(pipeline, key);
        if (!PersistedThreads.Restore(key, thread))
        {
            threads.TryRemove(key, out _);
            return null;
        }
        engram?.MarkHistoryRestored(key, PersistedThreads.ReadMeta(key)?.EngramSwept ?? Engram.ConversationCount(thread));
        Broadcast(new AppEvent("threadUpdated", key));
        return thread;
    }

    /// <summary>Deletes a saved thread for good — its snapshot, attachments and scratchpad.</summary>
    public bool DeletePersisted(string key)
    {
        if (!PersistedThreads.Exists(key))
            return false;
        string? savedOwner = GetPersistedInfo(key)?.OwnerId;
        PersistedThreads.Delete(key);
        Broadcast(new AppEvent("threadDeleted", key) { OwnerId = savedOwner });
        return true;
    }

    /// <summary>Renames a thread the user named it themselves: sets CustomTitle (which also stops auto-renaming).
    /// Handles both live threads and saved ones. Empty title clears the custom name.</summary>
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
    // Seeds a dialogue thread with a scripted transcript so a sweep can be tested in isolation,
    // without driving the live Dialogue pipeline turn by turn. RunEngram rebuilds Context from the
    // transcript itself, so pronoun resolution still works.
    public Thread SeedScriptedThread(string threadKey, IReadOnlyList<ThreadMessage> turns)
    {
        Thread thread = GetOrCreateThread(ThreadPipeline.Dialogue, threadKey);
        thread.Seed(turns);
        return thread;
    }

    // Triggers one Engram sweep directly and awaits it. Returns false if Engram isn't loaded.
    public async Task<bool> RunEngramSweepAsync(string threadKey)
    {
        if (engram is null)
            return false;
        await engram.RunEngram(threadKey, "eval");
        return true;
    }

    /// <summary>Supplies the user's coding-conventions text (set by the API module, which owns the store). The Code
    /// pipeline applies it to every code thread each turn — see <see cref="Coder.RefreshConventions"/>.</summary>
    public static Func<string?>? ConventionsProvider { get; set; }

    /// <summary>Starts the MCP servers listed in McpServers.json, in the background of start-up.</summary>
    public static Task StartMcpServersAsync() => McpTools.ReloadAsync();

    /// <summary>Saves the coding-conventions text (set by the API module alongside <see cref="ConventionsProvider"/>).</summary>
    public static Action<string>? ConventionsSaver { get; set; }

    public void SetCodeThreadContext(string threadKey, string? projectMap, string? conventions, string? rules)
        => codeArchitect?.SetThreadContext(threadKey, projectMap, conventions, rules);

    /// <summary>Sends a prompt directly through the Code pipeline, bypassing classification.
    /// Used by the desktop client which always needs code-aware responses.</summary>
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
        // No outer acquire — codePipeline.ExecuteAsync -> codeArchitect.Prompt already acquires
        // codeArchitect's own queue per step. Same deadlock risk as Route if held here too.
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

        // Cancel-cascade: aborting a parent must deterministically abort any live sub-threads
        // (e.g. in-flight Coder steps under a CodeArchitect plan). Recurses through grandchildren.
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

    /// <summary>Mirror the user's safety toggle onto the thread so the Coder's tool layer can enforce it.
    /// Persistent per thread; CodePipeline clears it when a plan is approved. No-op if the thread doesn't
    /// exist yet (the injected prompt still steers that first turn).</summary>
    public void SetSafeMode(string threadKey, bool on)
    {
        if (threads.TryGetValue(threadKey, out Thread? thread))
            thread.SafeMode = on;
    }

    /// <summary>The user jumped in mid-turn ("stop and read this, then continue"). Unlike Interrupt, the turn
    /// is NOT cancelled — the message is queued and the running agent loop folds it into its current chain of
    /// thought (mid-think, or at the next tool-round boundary). The agent adds it to the history when it folds it in,
    /// so the transcript shows what she'd done by then; returns false if the thread isn't currently streaming
    /// (nothing to interject into — the caller should send a normal message instead).</summary>
    /// <summary>Undoes the file changes from Ari's last reply that changed files in this conversation. Null when there is no such thread.</summary>
    public string? RevertEdits(string threadKey, int replies = 1)
        => threads.TryGetValue(threadKey, out Thread? thread) ? thread.Edits.RevertLast(replies, excludeCurrent: IsThreadProcessing(threadKey)) : null;

    public bool Interject(string threadKey, string username, string text, List<Attachment> attachments, string? clientId = null)
    {
        if (string.IsNullOrWhiteSpace(text) && attachments.Count == 0)
            return false;
        if (!threads.TryGetValue(threadKey, out Thread? thread))
            return false;
        // Busy counts from the moment the message is received, not only once she is writing: while she recalls memory or reads the
        // conversation the message waits in the queue and the agent folds it in at its first step.
        if (thread.State != ThreadState.Streaming && !IsThreadProcessing(threadKey))
            return false;

        // The message reaches the chat when the agent folds it in, at the point in her reply where it landed.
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

        int deleted = 0;
        foreach (string dir in Directory.GetDirectories(scratchpadRoot))
        {
            try { Directory.Delete(dir, recursive: true); deleted++; }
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
