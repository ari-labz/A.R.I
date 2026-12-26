using System.Text;
using ARI.BrainVault;
using ARI.Common;

namespace ARI.LLM;

internal static class ToolFactories
{
    private static readonly Dictionary<string, Func<Thread, Tool?>> factories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["git"] = t => t.FilesystemRoot is { } r ? GitMulti.Discover(r, t) : null,

        // The one thing GitMulti can't do, since it only discovers repos already there.
        ["git_clone"] = t => t.FilesystemRoot is { } r && !IsVault(t, r) ? new GitClone(r) : null,

        ["deliver_file"]      = t => new DeliverFile(t),
        ["create_scratchpad"] = t => new CreateScratchpad(t),

        ["preview_file"]   = t => Fs(t) is { } fs ? new PreviewFile(fs)   : null,
        ["read_file"]      = t => Fs(t) is { } fs ? new Read(fs)      : null,
        ["read_document"]  = t => Fs(t) is { } fs ? new ReadDocument(fs)  : null,
        ["read_docx"]      = t => Fs(t) is { } fs ? new ReadDocument(fs, "read_docx", "docx", "Read a Word document (.docx). With only a path you get its length and the opening; then use pages to read sections, or find to search the whole document for a word and see where it appears. Check the contents before editing with edit_docx.", "pages", "find") : null,
        ["read_xlsx"]      = t => Fs(t) is { } fs ? new ReadDocument(fs, "read_xlsx", "xlsx", "Read an Excel workbook (.xlsx). With only a path you get each sheet's name, size and its first rows; then name a sheet and a range such as A1:F50 to read cells, or use find to locate a value anywhere in the workbook.", "find", "sheet", "range") : null,
        ["read_pdf"]      = t => Fs(t) is { } fs ? new ReadDocument(fs, "read_pdf", "pdf", "Read a PDF. With only a path you get its page count and the opening; for a long PDF use find to locate a word (it names the pages), then pages to read just those. A scanned page with no text layer is shown as a picture; set look to see any pages as pictures (charts, diagrams, layout).", "pages", "find") : null,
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

        ["search_vault"] = t => Fs(t) is { } fs ? new SearchVault(fs) : null,

        // Only through Modules.Projects, never the API directly.
        ["list_projects"]     = _ => Modules.Projects is not null ? new ListProjects()     : null,
        ["create_project"]    = _ => Modules.Projects is not null ? new CreateProject()    : null,
        ["rename_project"]    = _ => Modules.Projects is not null ? new RenameProject()    : null,
        ["bind_project"]      = t => Modules.Projects is not null ? new BindProject(t)     : null,
        ["set_project_path"]  = _ => Modules.Projects is not null ? new SetProjectPath()   : null,
        ["project_notes"]     = t => t.ProjectId is { } project && !t.Internal && !(t.Medium == ThreadMedium.Channel && t.IsGuarded) ? new ProjectNotes(project) : null,

        // Only through ICalendarModule, never ARI.Calendar directly.
        ["create_event"]    = _ => Modules.Calendar is not null ? new CreateEvent()    : null,
        ["create_reminder"] = _ => Modules.Calendar is not null ? new CreateReminder() : null,
        ["list_events"]     = _ => Modules.Calendar is not null ? new ListEvents()     : null,
        ["delete_entry"]    = _ => Modules.Calendar is not null ? new DeleteEntry()    : null,

        ["sleep"] = t => Modules.Calendar is not null && !t.Internal && t.Medium != ThreadMedium.Channel && t.Pipeline is (ThreadPipeline.Dialogue or ThreadPipeline.Code) ? new SleepInChat(t) : null,
        ["ring_someone"] = t => t.Internal || t.Pipeline is ThreadPipeline.Speech ? null : new RingSomeone(t),
        ["settings"] = t => t.Internal ? null : new SettingsTool(t),
        ["hang_up"] = t => !t.Internal && t.Pipeline is ThreadPipeline.Speech ? new HangUpTool(t) : null,
        ["think"] = t => !t.Internal && t.Pipeline is ThreadPipeline.Speech ? new ThinkAloud(t) : null,

        // The persona is global, not project-bound.
        ["propose_persona_edit"] = t => new ProposePersonaEdit(t),

        ["search_brain"]   = t => new SearchBrain(t),
        ["memories_on"]    = _ => new MemoriesOn(),
        ["recall_memory"]  = t => new RecallMemory(t),
        ["ask_memory"]     = t => new AskMemory(t),
        ["create_memory"]  = t => Brain.Ready ? new CreateMemory(t) : null,
        ["edit_memory"]    = t => Brain.Ready ? new EditMemory(thread: t) : null,
        ["delete_memory"]  = _ => Brain.Ready ? new DeleteMemory() : null,
        ["get_time"]       = _ => new GetTime(),
        ["recent_activity"] = _ => new RecentActivity(),

        ["fetch_page"]  = t => new FetchPage(t),


        ["spawn_agent"]    = t => SubagentManager.AvailableFor(t) ? new SpawnAgent(t)   : null,
        ["wait_for_agent"] = t => SubagentManager.AvailableFor(t) ? new WaitForAgent(t) : null,
        ["cancel_agent"]   = t => SubagentManager.AvailableFor(t) ? new CancelAgent(t)  : null,
        ["merge_agent_work"]   = t => SubagentManager.AvailableFor(t) && t.FilesystemRoot is not null ? new AgentWorkTool(t, merge: true)  : null,
        ["discard_agent_work"] = t => SubagentManager.AvailableFor(t) && t.FilesystemRoot is not null ? new AgentWorkTool(t, merge: false) : null,

        // The same shape a custom tool has.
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
        ["present_image"]  = t => ImagesAvailable || Brain.Ready ? new PresentImage(t)  : null,
    };

    internal static bool ImagesAvailable =>
        Modules.ImageGen?.IsReady == true || (PluginTools.Find("generate_image") is { } owned && PluginTools.IsAvailable(owned.Plugin));

    private static Tool With<T>(Thread t) where T : Tool, new() => new T { CallThread = t };

    private static readonly HashSet<string> adminChatOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "shell", "shell_job", "run_code", "http_request", "download_file", "ssh", "browser", "tool_docs", "write_tool", "test_tool", "read_tool", "list_my_tools", "delete_tool",
        "plugin_docs", "write_plugin", "test_plugin", "read_plugin", "list_my_plugins", "delete_plugin",
    };

    internal static bool Withheld(string name, Thread t) => (t.IsGuarded && masterOnlyTools.Contains(name)) || (adminChatOnly.Contains(name) && !t.IsAdminChat);

    private static bool IsVault(Thread t, string root) => t.IsBrainVault || Directory.Exists(Path.Combine(root, ".obsidian"));

    private static FileSystem? Fs(Thread t)
    {
        if (t.FilesystemRoot is not { } r)
            return t.Internal ? null : new ThreadFileSystem(t);
        bool isVault = t.IsBrainVault || Directory.Exists(Path.Combine(r, ".obsidian"));
        return new ServerFileSystem(r, t.Ct, brainVault: isVault, snapshotSource: () => t.Snapshots);
    }

    internal static void SyncPinned(Thread t)
    {
        if (t.Internal)
            return;
        foreach (string name in ToolRegistry.PinnedNames())
        {
            bool withheld = (t.IsGuarded && masterOnlyTools.Contains(name)) || (adminChatOnly.Contains(name) && !t.IsAdminChat);
            if (t.tools.ContainsKey(name))
            {
                if (withheld)
                    t.UnregisterTool(name);
                continue;
            }
            if (!withheld && TryBuild(name, t, out Tool tool))
                tool.Register(t);
        }
        foreach (string name in t.tools.Keys.ToList())
            // A chat gets its first tools before it is known whose it is.
            if (Withheld(name, t))
                t.UnregisterTool(name);
            else if (PluginTools.Find(name) is { } owned && !PluginTools.IsAvailable(owned.Plugin))
                t.UnregisterTool(name);
        // With no search plugin running, her browser is how she searches. Left for her to load, she said she couldn't search.
        if (!SearchPluginOn && !t.tools.ContainsKey("browser") && !Withheld("browser", t) && ToolRegistry.IsEnabled("browser") && TryBuild("browser", t, out Tool browser))
            browser.Register(t);
    }

    internal static bool SearchPluginOn => WebRoles.SearchTools().Any(n => PluginTools.Find(n) is { } found && PluginTools.IsAvailable(found.Plugin));

    private static readonly string[] filesystemReadToolNames  = ["preview_file", "read_file", "read_document", "read_docx", "read_xlsx", "read_pdf", "read_pptx", "list_directory", "search_files", "find_files", "search_vault"];
    private static readonly string[] filesystemWriteToolNames = ["edit_file", "edit_files", "write_file", "write_xlsx", "edit_xlsx", "write_docx", "edit_docx", "write_pptx", "write_pdf", "make_chart", "ocr", "edit_image", "convert_document", "archive", "pdf_merge", "pdf_extract_pages", "deliver_file", "create_scratchpad", "build_project"];

    // Call immediately after binding a root so the tools work in the same turn.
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

    internal static bool IsCoreBuiltIn(string name) => factories.ContainsKey(name) && !pluginReplaceable.Contains(name);

    // While that plugin runs, its version replaces the built-in.
    private static readonly HashSet<string> pluginReplaceable = new(StringComparer.OrdinalIgnoreCase) { "generate_image" };

    internal static bool IsBuiltIn(string name) => factories.ContainsKey(name) || PluginTools.IsProvided(name);

    // The real reason, so ARI doesn't guess.
    internal static string UnavailableReason(string toolName, Thread thread) => toolName.ToLowerInvariant() switch
    {
        _ when !ToolRegistry.IsEnabled(toolName) => "it has been switched off in the control panel",
        _ when thread.IsGuarded && masterOnlyTools.Contains(toolName) => "it isn't available in this conversation",
        _ when PluginTools.Find(toolName) is { } owned => PluginTools.WhyUnavailable(owned.Plugin),
        "spawn_agent" or "wait_for_agent" or "cancel_agent" when SubagentManager.Agent is null
                                                         => "subagents aren't configured on this server",
        "spawn_agent" or "wait_for_agent" or "cancel_agent" => "subagents aren't available here (only in direct conversations, not group chats on chat services or agent threads)",
        "create_event" or "create_reminder" or "list_events" or "delete_entry" or "sleep" => "the calendar isn't running",
        "list_projects" or "create_project" or "rename_project" or "bind_project" or "set_project_path" => "the projects module isn't running",
        "project_notes" => "this conversation isn't in a project",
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

    // So anyone else she talks to never gets them.
    private static readonly HashSet<string> masterOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "search_brain", "recall_memory", "ask_memory", "memories_on", "create_memory", "edit_memory", "delete_memory", "neighbours",
        "create_event", "create_reminder", "list_events", "delete_entry", "sleep", "propose_persona_edit", "ring_someone", "settings", "recent_activity",
        "list_projects", "create_project", "rename_project", "bind_project", "set_project_path",
        "git", "git_clone",
        "build_project",   // runs the project's own build scripts on this machine
        "code_rule",       // changes the rules every future code review holds the Coder to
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
        if (PluginTools.Find(toolName) is { } owned)
        {
            if (!PluginTools.IsAvailable(owned.Plugin) || owned.Tool.Create(thread) is not { } made)
                return false;
            tool = made;
            return true;
        }
        // They can do anything their server can.
        if (McpTools.IsMcp(toolName))
        {
            if (thread.IsGuarded || McpTools.Create(toolName) is not { } mcp)
                return false;
            tool = mcp;
            return true;
        }
        // Only the admin can add or change them.
        if (CustomTools.IsCustom(toolName))
        {
            tool = CustomTools.Host(toolName, thread);
            return true;
        }
        if (!factories.TryGetValue(toolName, out Func<Thread, Tool?>? factory))
            return false;
        if (factory(thread) is not { } built)
            return false;
        tool = built;
        return true;
    }

    // A tool always arrives with its whole group, and the group's description with it: the description is where the
    // guidance for using the tools together lives, and a tool loaded alone can tell ARI to call a sibling that isn't
    // registered. That happened with generate_image loaded by name: its result said "call present_image", the tool
    // grammar only allows registered names, and "pr..." came out as propose_persona_edit.
    internal static string LoadWithGroup(string name, Thread thread, HashSet<string>? groupsDone = null)
    {
        if (ToolGroups.GroupOf(name) is { } group)
        {
            if (groupsDone is not null && !groupsDone.Add(group))
                return "";
            if (!ToolGroups.TryGet(group, out ToolGroupDef def))
                return "";
            (List<Tool> loaded, List<string> unavailable) = LoadGroup(group, thread);
            if (loaded.Count == 0)
                return $"'{name}' isn't available: {UnavailableReason(unavailable.FirstOrDefault() ?? name, thread)}.";
            StringBuilder sb = new();
            sb.AppendLine($"Group: {group} — {def.Description}");
            sb.AppendLine("Tools loaded:");
            foreach (Tool tool in loaded)
                sb.AppendLine($"  • {tool.Name} — {tool.SchemaDescription}");
            if (unavailable.Count > 0)
                sb.AppendLine($"Not available here: {string.Join(", ", unavailable.Select(n => $"{n} ({UnavailableReason(n, thread)})"))}.");
            return sb.ToString().TrimEnd();
        }
        if (thread.tools.ContainsKey(name))
            return $"  • {name} — already loaded";
        if (!TryBuild(name, thread, out Tool single))
            return "";
        single.Register(thread);
        return $"  • {single.Name} — {single.SchemaDescription}";
    }

    internal static (List<Tool> Loaded, List<string> Unavailable) LoadGroup(string group, Thread thread)
    {
        List<Tool> loaded = new();
        List<string> unavailable = new();
        if (ToolGroups.TryGet(group, out ToolGroupDef def))
            foreach (string name in def.Tools)
                if (TryBuild(name, thread, out Tool tool))
                {
                    tool.Register(thread);
                    loaded.Add(tool);
                }
                else
                    unavailable.Add(name);
        return (loaded, unavailable);
    }

    // No owning agent needed.
    private sealed class BuildProjectTool : Tool
    {
        private readonly Thread thread;
        private readonly string root;
        internal BuildProjectTool(Thread thread, string root)
        {
            this.thread = thread;
            this.root = root;
        }

        internal override string Name   => "build_project";
        internal override object Schema => Coder.BuildProjectSchema;
        internal override Func<string, string>? Display => _ => "<!--ari-tool-start:build_project:project-->";

        internal override Task<ToolResult> Execute(string argsJson)
            => Coder.BuildTouched(thread.TouchedFiles, root, thread.Ct).AsToolResult();
    }
}
