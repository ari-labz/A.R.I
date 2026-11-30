using ARI.BrainVault;
using ARI.Common;

namespace ARI.LLM;

/// <summary>
/// The single global tool-construction registry. Every deferrable tool name maps to ONE factory, callable
/// for any thread regardless of which agent is running on it — there is no per-agent allowlist. Whether a
/// tool actually resolves depends only on what context the thread has bound (Thread.FilesystemRoot etc.), the
/// same way a real assistant can't edit files with no project open, whoever's asking. Trust that an agent
/// won't reach for a group it has no business touching is a prompting concern (each agent's system prompt),
/// not something enforced here.
/// </summary>
internal static class ToolFactories
{
    private static readonly Dictionary<string, Func<Thread, Tool?>> factories = new(StringComparer.OrdinalIgnoreCase)
    {
        // The one git tool: auto-discovers the repos in the bound folder (project or Brain vault) so ARI
        // never constructs paths. Every commit it makes is signed via AriGit.
        ["git"] = t => t.FilesystemRoot is { } r ? GitMulti.Discover(r, t) : null,

        // Clones a repo from any host into the project — the one thing GitMulti can't do, since it only
        // discovers repos that already exist on disk. Never in the Brain vault: the memory agents preload
        // git_tools for commits, and nothing should ever clone into the Brain.
        ["git_clone"] = t => t.FilesystemRoot is { } r && !IsVault(t, r) ? new GitClone(r) : null,

        ["deliver_file"]      = t => new DeliverFile(t.Key),
        ["create_scratchpad"] = t => new CreateScratchpad(t),

        ["preview_file"]   = t => Fs(t) is { } fs ? new PreviewFile(fs)   : null,
        ["read_file"]      = t => Fs(t) is { } fs ? new Read(fs)      : null,
        ["read_document"]  = t => Fs(t) is { } fs ? new ReadDocument(fs)  : null,
        ["read_docx"]      = t => Fs(t) is { } fs ? new ReadDocument(fs, "read_docx", "docx", "Read a Word document (.docx). With only a path you get its length and the opening; then use pages to read sections, or find to search the whole document for a word and see where it appears. Check the contents before editing with edit_docx.", "pages", "find") : null,
        ["read_xlsx"]      = t => Fs(t) is { } fs ? new ReadDocument(fs, "read_xlsx", "xlsx", "Read an Excel workbook (.xlsx). With only a path you get each sheet's name, size and its first rows; then name a sheet and a range such as A1:F50 to read cells, or use find to locate a value anywhere in the workbook.", "find", "sheet", "range") : null,
        ["read_pdf"]      = t => Fs(t) is { } fs ? new ReadDocument(fs, "read_pdf", "pdf", "Read a PDF. With only a path you get its page count and the opening; for a long PDF use find to locate a word (it names the pages), then pages to read just those. A scanned PDF with no text layer comes back empty.", "pages", "find") : null,
        ["read_pptx"]      = t => Fs(t) is { } fs ? new ReadDocument(fs, "read_pptx", "pptx", "Read a PowerPoint deck (.pptx), slide by slide including speaker notes. With only a path you get the slide count and the first slides; use pages to read specific slides or find to search the whole deck.", "pages", "find") : null,
        ["write_xlsx"]     = t => With<WriteXlsx>(t),
        ["edit_xlsx"]      = t => With<EditXlsx>(t),
        ["write_docx"]     = t => With<WriteDocx>(t),
        ["edit_docx"]      = t => With<EditDocx>(t),
        ["write_pptx"]     = t => With<WritePptx>(t),
        ["write_pdf"]      = t => With<WritePdf>(t),
        ["make_chart"]     = t => With<MakeChart>(t),
        ["show_visual"]    = t => t.Medium == ThreadMedium.Channel ? null : new ShowVisual(t),
        ["preview_animation"] = t => new PreviewAnimation(t),
        ["preview_model"]  = t => new PreviewModel(t),
        ["archive"]        = t => With<Archive>(t),
        ["ocr"]            = t => With<Ocr>(t),
        ["edit_image"]     = t => With<EditImage>(t),
        ["convert_document"] = t => With<ConvertDocument>(t),
        ["pdf_merge"]      = t => With<PdfMerge>(t),
        ["pdf_extract_pages"] = t => With<PdfExtractPages>(t),
        ["list_directory"] = t => Fs(t) is { } fs ? new ListDirectory(fs) : null,
        ["search_files"]   = t => Fs(t) is { } fs ? new SearchFiles(fs)   : null,
        ["find_files"]     = t => Fs(t) is { } fs ? new FindFiles(fs)     : null,
        ["edit_file"]      = t => Fs(t) is { } fs ? new EditFile(fs)      : null,
        ["edit_files"]     = t => Fs(t) is { } fs ? new EditFiles(fs)     : null,
        ["write_file"]     = t => Fs(t) is { } fs ? new WriteFile(fs)     : null,
        ["revert_edits"]   = t => t.Internal ? null : new RevertEdits(t),

        ["build_project"] = t => t is { FilesystemRoot: { } r, IsRemoteProject: false } ? new BuildProjectTool(t, r) : null,
        ["code_rule"]     = _ => new CodeRuleTool(),

        // No index, no database, nothing shared with ARI.Brain — see SearchVault.cs.
        ["search_vault"] = t => Fs(t) is { } fs ? new SearchVault(fs) : null,

        // project_tools — reach project creation only through Modules.Projects (ARI.Common's
        // IProjectService), never a direct ARI.API reference. Unavailable if nothing's registered it
        // yet (shouldn't happen post-startup, but the null-check keeps this consistent with every
        // other "not available in this context" factory here).
        ["list_projects"]     = _ => Modules.Projects is not null ? new ListProjects()     : null,
        ["create_project"]    = _ => Modules.Projects is not null ? new CreateProject()    : null,
        ["rename_project"]    = _ => Modules.Projects is not null ? new RenameProject()    : null,
        ["bind_project"]      = t => Modules.Projects is not null ? new BindProject(t)     : null,
        ["set_project_path"]  = _ => Modules.Projects is not null ? new SetProjectPath()   : null,

        // calendar_tools — reach the calendar only through ICalendarModule (ARI.Common), never a
        // direct reference to ARI.Calendar's domain classes. Always available once the module is up.
        ["create_event"]    = _ => Modules.Calendar is not null ? new CreateEvent()    : null,
        ["create_reminder"] = _ => Modules.Calendar is not null ? new CreateReminder() : null,
        ["list_events"]     = _ => Modules.Calendar is not null ? new ListEvents()     : null,
        ["delete_entry"]    = _ => Modules.Calendar is not null ? new DeleteEntry()    : null,

        // Available on any thread — the persona is global, not project-bound.
        ["propose_persona_edit"] = t => new ProposePersonaEdit(t),

        // Brain tools — always available; use the global brain index and vault, no project binding needed.
        ["search_brain"]   = t => new SearchBrain(t),
        ["memories_on"]    = _ => new MemoriesOn(),
        ["recall_memory"]  = t => new RecallMemory(t),
        ["ask_memory"]     = t => new AskMemory(t),
        ["create_memory"]  = _ => Brain.Ready ? new CreateMemory() : null,
        ["edit_memory"]    = _ => Brain.Ready ? new EditMemory() : null,
        ["delete_memory"]  = _ => Brain.Ready ? new DeleteMemory() : null,
        ["get_time"]       = _ => new GetTime(),
        ["recent_activity"] = _ => new RecentActivity(),

        // Web tools — always available regardless of project/vault context.
        ["fetch_page"]  = _ => new FetchPage(),


        // Image generation — only available when the ImageGen module is enabled and ComfyUI is ready.
        // subagent_tools — conversations only: never on internal threads (no nesting) or Discord server channels.
        ["spawn_agent"]    = t => SubagentManager.AvailableFor(t) ? new SpawnAgent(t)   : null,
        ["wait_for_agent"] = t => SubagentManager.AvailableFor(t) ? new WaitForAgent(t) : null,
        ["cancel_agent"]   = t => SubagentManager.AvailableFor(t) ? new CancelAgent(t)  : null,
        ["merge_agent_work"]   = t => SubagentManager.AvailableFor(t) && t.FilesystemRoot is not null ? new AgentWorkTool(t, merge: true)  : null,
        ["discard_agent_work"] = t => SubagentManager.AvailableFor(t) && t.FilesystemRoot is not null ? new AgentWorkTool(t, merge: false) : null,

        // Tools written in the [Tool]/[Param] style: the same shape a custom tool has, so each can be read and forked in the Tools tab.
        ["shell"]          = t => With<Shell>(t),
        ["shell_job"]      = t => With<ShellJob>(t),
        ["jobs"]           = t => With<Jobs>(t),
        ["run_code"]       = t => With<RunCode>(t),
        ["http_request"]   = t => With<HttpRequest>(t),
        ["download_file"]  = t => With<DownloadFile>(t),
        ["ssh"]            = t => With<Ssh>(t),
        ["todo"]           = t => With<Todo>(t),
        ["list_chats"]     = t => With<ListChats>(t),
        ["read_chat"]      = t => With<ReadChat>(t),
        ["search_chats"]   = t => With<SearchChats>(t),
        ["list_skills"]    = t => With<ListSkills>(t),
        ["read_skill"]     = t => With<ReadSkill>(t),
        ["write_skill"]    = t => With<WriteSkill>(t),
        ["delete_skill"]   = t => With<DeleteSkill>(t),
        ["import_skill"]   = t => With<ImportSkill>(t),
        ["tool_docs"]      = t => With<ToolDocs>(t),
        ["write_tool"]     = t => With<WriteTool>(t),
        ["test_tool"]      = t => With<TestTool>(t),
        ["read_tool"]      = t => With<ReadTool>(t),
        ["list_my_tools"]  = t => With<ListMyTools>(t),
        ["delete_tool"]    = t => With<DeleteTool>(t),
        ["plugin_docs"]    = t => With<PluginDocs>(t),
        ["write_plugin"]   = t => With<WritePlugin>(t),
        ["test_plugin"]    = t => With<TestPlugin>(t),
        ["read_plugin"]    = t => With<ReadPlugin>(t),
        ["list_my_plugins"] = t => With<ListMyPlugins>(t),
        ["delete_plugin"]  = t => With<DeletePlugin>(t),

        ["browser"]        = t => new BrowserTool(t),

        ["generate_image"] = t => Modules.ImageGen?.IsReady == true ? new GenerateImage(t) : null,
        ["present_image"]  = t => ImagesAvailable ? new PresentImage(t)  : null,
    };

    /// <summary>Whether Ari can make pictures right now: the ImageGen module is ready, or a running plugin brings generate_image.</summary>
    internal static bool ImagesAvailable =>
        Modules.ImageGen?.IsReady == true || (PluginTools.Find("generate_image") is { } owned && PluginTools.IsAvailable(owned.Plugin));

    private static Tool With<T>(Thread t) where T : Tool, new() => new T { CallThread = t };

    private static readonly HashSet<string> adminChatOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "shell", "shell_job", "run_code", "http_request", "download_file", "ssh", "browser", "tool_docs", "write_tool", "test_tool", "read_tool", "list_my_tools", "delete_tool",
        "plugin_docs", "write_plugin", "test_plugin", "read_plugin", "list_my_plugins", "delete_plugin",
    };

    /// <summary>True when this conversation is never given the tool at all (owner-only tools on a guest's or Discord thread), so there is nothing to tell her about it.</summary>
    internal static bool Withheld(string name, Thread t) => (t.IsGuarded && masterOnlyTools.Contains(name)) || (adminChatOnly.Contains(name) && !t.IsAdminChat);

    private static bool IsVault(Thread t, string root) => t.IsBrainVault || Directory.Exists(Path.Combine(root, ".obsidian"));

    // With no project bound, a conversation's file tools work in a scratchpad made on first use (see ThreadFileSystem), so
    // they can be loaded from the first message instead of waiting for create_scratchpad.
    private static FileSystem? Fs(Thread t)
    {
        if (t.FilesystemRoot is not { } r) return t.Internal ? null : new ThreadFileSystem(t);
        bool isVault = t.IsBrainVault || Directory.Exists(Path.Combine(r, ".obsidian"));
        return new ServerFileSystem(r, t.Ct, brainVault: isVault, snapshotSource: () => t.Snapshots);
    }

    /// <summary>Loads the pinned tools onto a conversation (and takes back the owner-only ones from a guest's). Safe to call again:
    /// it only adds what's missing, so it runs when the conversation is made and again on each message, when we know who is talking.</summary>
    internal static void SyncPinned(Thread t)
    {
        if (t.Internal)
            return;
        foreach (string name in ToolRegistry.PinnedNames())
        {
            // Tools that act on this machine are only ever given to the owner chatting in the app, never a Discord or guest thread.
            bool withheld = (t.IsGuarded && masterOnlyTools.Contains(name)) || (adminChatOnly.Contains(name) && !t.IsAdminChat);
            if (t.tools.ContainsKey(name))
            {
                if (withheld) t.UnregisterTool(name);
                continue;
            }
            if (!withheld && TryBuild(name, t, out Tool tool))
                tool.Register(t);
        }
        foreach (string name in t.tools.Keys.ToList())
            if (PluginTools.Find(name) is { } owned && !PluginTools.IsAvailable(owned.Plugin)) t.UnregisterTool(name);
    }

    // Filesystem tool names that unlock when a FilesystemRoot is set.
    // Read-only subset registered for dream/read-only agents; full set for normal agents.
    private static readonly string[] filesystemReadToolNames  = ["preview_file", "read_file", "read_document", "read_docx", "read_xlsx", "read_pdf", "read_pptx", "list_directory", "search_files", "find_files", "search_vault"];
    private static readonly string[] filesystemWriteToolNames = ["edit_file", "edit_files", "write_file", "write_xlsx", "edit_xlsx", "write_docx", "edit_docx", "write_pptx", "write_pdf", "make_chart", "ocr", "edit_image", "convert_document", "archive", "pdf_merge", "pdf_extract_pages", "deliver_file", "create_scratchpad", "build_project"];

    /// <summary>
    /// Registers all filesystem tools that now resolve for the thread. Call this immediately after
    /// setting thread.FilesystemRoot (i.e. in bind_project and create_scratchpad) so the tools are
    /// available in the same tool-call step — no OnStepComplete round-trip needed.
    /// Pass readOnly=true to register only the Read-access subset (used by the Dreamer).
    /// </summary>
    internal static void RegisterFilesystemTools(Thread thread, bool readOnly = false)
    {
        IEnumerable<string> names = readOnly
            ? filesystemReadToolNames
            : filesystemReadToolNames.Concat(filesystemWriteToolNames);

        foreach (string name in names)
            if (TryBuild(name, thread, out Tool tool))
                tool.Register(thread);
    }

    internal static IEnumerable<string> AllNames() => factories.Keys.Concat(CustomTools.Names).Concat(PluginTools.Names).Concat(McpTools.Names).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>True for a tool ARI itself ships, not one a plugin brought.</summary>
    internal static bool IsCoreBuiltIn(string name) => factories.ContainsKey(name) && !pluginReplaceable.Contains(name);

    /// <summary>Built-in tools a plugin may bring its own version of. While that plugin runs, its version is the one Ari gets
    /// (TryBuild asks plugins first). generate_image: the ComfyUI plugin replaces the ImageGen module's.</summary>
    private static readonly HashSet<string> pluginReplaceable = new(StringComparer.OrdinalIgnoreCase) { "generate_image" };

    internal static bool IsBuiltIn(string name) => factories.ContainsKey(name) || PluginTools.IsProvided(name);

    /// <summary>Why a known tool didn't resolve for this thread — the real reason, so ARI doesn't blame a
    /// missing project binding for everything (e.g. git fails on a bound project with no repos in it).</summary>
    internal static string UnavailableReason(string toolName, Thread thread) => toolName.ToLowerInvariant() switch
    {
        _ when !ToolRegistry.IsEnabled(toolName) => "it has been switched off in the control panel",
        _ when thread.IsGuarded && masterOnlyTools.Contains(toolName) => "it isn't available in this conversation",
        _ when PluginTools.Find(toolName) is { } owned => PluginTools.WhyUnavailable(owned.Plugin),
        "spawn_agent" or "wait_for_agent" or "cancel_agent" when SubagentManager.Agent is null
                                                         => "subagents aren't configured on this server",
        "spawn_agent" or "wait_for_agent" or "cancel_agent" => "subagents aren't available here (only in direct conversations, not group chats on chat services or agent threads)",
        "create_event" or "create_reminder" or "list_events" or "delete_entry" => "the calendar isn't running",
        "list_projects" or "create_project" or "rename_project" or "bind_project" or "set_project_path" => "the projects module isn't running",
        "create_memory" or "edit_memory" or "delete_memory" => "the brain isn't ready",
        "generate_image" or "present_image" => "image generation isn't set up or isn't ready (ComfyUI)",
        _ => FilesystemReason(toolName, thread),
    };

    private static string FilesystemReason(string toolName, Thread thread) => thread.FilesystemRoot switch
    {
        null when !filesystemToolNames.Contains(toolName) => "it needs a module or connection that isn't available right now",
        null => "this conversation has no project bound on the server — call bind_project first",
        { } root when toolName.Equals("git", StringComparison.OrdinalIgnoreCase) => $"no git repositories were found in {root}",
        _ => "it needs a module or connection that isn't available right now",
    };

    private static readonly HashSet<string> filesystemToolNames = new(filesystemReadToolNames.Concat(filesystemWriteToolNames).Append("git").Append("git_clone").Append("build_project"), StringComparer.OrdinalIgnoreCase);

    // Tools that reach the Master's own life, so anyone else she talks to never gets them.
    private static readonly HashSet<string> masterOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "search_brain", "recall_memory", "ask_memory", "memories_on", "create_memory", "edit_memory", "delete_memory", "neighbours",
        "create_event", "create_reminder", "list_events", "delete_entry", "propose_persona_edit",
        "list_projects", "create_project", "rename_project", "bind_project", "set_project_path",
        "git", "git_clone",
        "build_project",   // runs the project's own build scripts on this machine
        "code_rule",       // changes the rules every future code review holds the Coder to
        // Run code, read other people's conversations, or change what Ari can do: the owner only.
        "shell", "shell_job", "run_code", "http_request", "download_file", "ssh", "list_chats", "read_chat", "search_chats",
        "browser", "list_skills", "read_skill", "write_skill", "delete_skill", "import_skill",
        "tool_docs", "write_tool", "test_tool", "read_tool", "list_my_tools", "delete_tool",
        "plugin_docs", "write_plugin", "test_plugin", "read_plugin", "list_my_plugins", "delete_plugin",
    };

    internal static bool TryBuild(string toolName, Thread thread, out Tool tool, bool ignoreSettings = false)
    {
        tool = null!;
        if (!ignoreSettings && !ToolRegistry.IsEnabled(toolName))
            return false;
        if (thread.IsGuarded && masterOnlyTools.Contains(toolName))
            return false;
        // A plugin's tools exist only while the plugin is switched on and running.
        if (PluginTools.Find(toolName) is { } owned)
        {
            if (!PluginTools.IsAvailable(owned.Plugin) || owned.Tool.Create(thread) is not { } made) return false;
            tool = made;
            return true;
        }
        // An MCP server's tools can do anything that server can, so they are the owner's only.
        if (McpTools.IsMcp(toolName))
        {
            if (thread.IsGuarded || McpTools.Create(toolName) is not { } mcp) return false;
            tool = mcp;
            return true;
        }
        // Custom tools are available to everyone Ari talks to. Only the admin can add or change one, in the control panel.
        if (CustomTools.IsCustom(toolName))
        {
            tool = CustomTools.Host(toolName, thread);
            return true;
        }
        if (!factories.TryGetValue(toolName, out Func<Thread, Tool?>? factory))
            return false;
        if (factory(thread) is not { } built) return false;
        tool = built;
        return true;
    }

    /// <summary>Registers every tool in a group that resolves for this thread. The one code path behind
    /// both request_tools and an agent's eager PreloadedTools — "make a group real" happens exactly once.</summary>
    internal static (List<Tool> Loaded, List<string> Unavailable) LoadGroup(string group, Thread thread)
    {
        List<Tool> loaded = new(); List<string> unavailable = new();
        if (ToolGroups.TryGet(group, out ToolGroupDef def))
            foreach (string name in def.Tools)
                if (TryBuild(name, thread, out Tool tool))
                {
                    tool.Register(thread);
                    loaded.Add(tool);
                }
                else unavailable.Add(name);
        return (loaded, unavailable);
    }

    /// <summary>build_project as a Tool, constructible from just a Thread + root — no owning agent needed
    /// (Coder.BuildTouched/BuildRemote are static; they don't touch instance state).</summary>
    private sealed class BuildProjectTool : Tool
    {
        private readonly Thread thread; private readonly string root;
        internal BuildProjectTool(Thread thread, string root) { this.thread = thread; this.root = root; }

        internal override string Name   => "build_project";
        internal override object Schema => Coder.BuildProjectSchema;
        internal override Func<string, string>? Display => _ => "<!--ari-tool-start:build_project:project-->";

        internal override Task<ToolResult> Execute(string argsJson)
            => Coder.BuildTouched(thread.TouchedFiles, root, thread.Ct).AsToolResult();
    }
}
