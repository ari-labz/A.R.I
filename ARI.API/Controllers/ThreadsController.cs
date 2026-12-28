using ARI.API.Auth;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using ARI.API;
using ARI.Common;
using ARI.LLM;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace ARI.API.Controllers;


[Route("api/v1/threads")]
[ApiController]
public class ThreadsController(ProjectStore projectStore, Auth.UserStore users) : ControllerBase, Microsoft.AspNetCore.Mvc.Filters.IActionFilter
{
    // Kept short because it goes into every turn's prompt.
    private const int MAX_API_CONTEXT_CHARS = 4000;
    private const int WATCH_WAIT_SECONDS = 20;
    private const int MAX_ZIP_ENTRIES = 5000;
    private const long MAX_ZIP_UNPACKED_BYTES = 200L * 1024 * 1024;
    private const int MAX_INLINE_TEXT_CHARS = 10_000;
    private const int BOOT_WAIT_MINUTES = 4;
    private const int BOOT_POLL_MS = 1000;
    private const int FALLBACK_CONTEXT_TOKENS = 8000;
    private const int CHARS_PER_TOKEN = 4;
    private const int HEARTBEAT_SECONDS = 15;

    private LLMModule? Llm => (LLMModule?)Modules.Llm;

    // The web client reads camelCase; bare Serialize would emit PascalCase and the client would see nothing.
    private static readonly JsonSerializerOptions sseJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // On ProjectStore so the REST path and the tool-call path share one map.
    private ConcurrentDictionary<string, string> ThreadProjects => projectStore.ThreadProjects;

    // Cleared after send.
    private static readonly ConcurrentDictionary<string, List<Attachment>> pendingMessageAttachments = new();
    // Text files written since the last send, mentioned to her on the next one.
    private static readonly ConcurrentDictionary<string, List<string>> pendingFileNotes = new();

    // Merged into the system prompt at send time, never shown as part of the conversation.
    private static readonly ConcurrentDictionary<string, string> pendingSystemContext = new();

    private string GetUsername()
    {
        // From the account as it is now, not the token, which can be weeks old.
        if (int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int callerId) && users.GetById(callerId) is { } account)
            return string.IsNullOrWhiteSpace(account.DisplayName) ? account.Username : account.DisplayName;
        string? displayName = User.FindFirstValue("displayName");
        if (!string.IsNullOrEmpty(displayName))
            return displayName;
        string? username = User.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrEmpty(username) ? "User" : username;
    }

    /// ##########################
    ///     Thread navigation helpers
    /// ##########################
    // Every action with an {id} passes through here, so no endpoint can forget the ownership check.
    void Microsoft.AspNetCore.Mvc.Filters.IActionFilter.OnActionExecuting(Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext context)
    {
        if (context.RouteData.Values["id"] is not string key || Llm is null)
            return;
        // Its id is a recording, not a thread.
        if (context.ActionDescriptor.RouteValues["action"] is nameof(GetDebugSession))
            return;
        if (Llm.Threads.TryGetValue(key, out LLM.Thread? thread))
        {
            if (!CanAccessThread(thread))
                context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
        }
        // An agent's sub-thread isn't in the table; whoever may see its chat may see it.
        else if (key.LastIndexOf(':') is > 0 and int cut && Llm.Threads.TryGetValue(key[..cut], out LLM.Thread? owner))
        {
            if (!CanAccessThread(owner))
                context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
        }
        // A saved thread isn't in memory but still belongs to its owner.
        else if (Llm.GetPersistedInfo(key) is { } saved)
        {
            if (!CanAccessOwner(saved.OwnerId))
                context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
        }
        // Only the first message may use a key nobody has used yet: it creates the thread and makes the caller its owner.
        else if (context.ActionDescriptor.RouteValues["action"] is not (nameof(Stream) or nameof(SetSystemContext) or nameof(NotifyTyping)))
            context.Result = new NotFoundObjectResult(new { error = "No such thread." });
        else if (!User.IsAdmin() && !Auth.ThreadAccess.IsClientKey(key))
            context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
    }

    private bool CanAccessOwner(string? ownerId) =>
        User.IsAdmin()
        || (ownerId is not null && ownerId == User.FindFirstValue(ClaimTypes.NameIdentifier));

    void Microsoft.AspNetCore.Mvc.Filters.IActionFilter.OnActionExecuted(Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext context) { }

    private bool CanAccessThread(LLM.Thread thread)
    {
        if (User.IsAdmin())
            return true;
        string? callerId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return thread.OwnerId == callerId;
    }

    private LLM.Thread? FindThread([FromRoute(Name = "id")] string threadKey)
    {
        if (Llm is null)
            return null;
        Llm.Threads.TryGetValue(threadKey, out LLM.Thread? t);
        return t;
    }

    private LLM.Thread GetOrCreateThread([FromRoute(Name = "id")] string threadKey)
    {
        bool isCode = Llm!.Threads.TryGetValue(threadKey, out LLM.Thread? existing)
                      && existing.Pipeline == ThreadPipeline.Code;
        LLM.Thread thread = isCode ? Llm.GetOrCreateCodeThread(threadKey) : Llm.GetOrCreateDialogueThread(threadKey);
        bool isAdmin = User.IsAdmin();
        // So guests only see their own.
        string? callerId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        thread.OwnerId ??= callerId;
        // An admin replying in someone else's thread must not turn it into one with their memory.
        thread.HasMemoryAccess = isAdmin && thread.OwnerId == callerId;
        return thread;
    }

    private bool CanUseProject(Project project)
        => User.IsAdmin()
           || (int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int callerId) && project.OwnerId == callerId);
    /// ##########################


    /// ##########################
    ///     Thread endpoints
    /// ##########################
    [HttpGet]
    public IActionResult GetThreads() => BuildThreadList(includeInternal: false);

    [HttpGet("~/api/v1/admin/debug/threads")]
    public IActionResult GetAllThreads() => BuildThreadList(includeInternal: true);

    private IActionResult BuildThreadList(bool includeInternal)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");

        IReadOnlyDictionary<string, LLM.Thread> allThreads = Llm.Threads;

        bool   callerIsAdmin = User.IsAdmin();
        string? selfId       = User.FindFirstValue(ClaimTypes.NameIdentifier);
        string? callerId     = callerIsAdmin ? null : selfId;
        HashSet<string> hidden = LoadHiddenKeys(selfId);

        // Each thread that belongs to somebody else carries their name, so the sidebar can group it under them.
        Dictionary<string, string?> ownerNames = new();
        string? OwnerNameFor(string? ownerId)
        {
            if (!callerIsAdmin || ownerId == selfId)
                return null;
            // Public Discord chats and integrations.
            if (ownerId is null)
                return "No owner";
            if (!ownerNames.TryGetValue(ownerId, out string? name))
            {
                Auth.User? u = int.TryParse(ownerId, out int id) ? users.GetById(id) : null;
                ownerNames[ownerId] = name = u is null ? null : (string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName);
            }
            return name;
        }

        List<ThreadEntry> threads = allThreads
            .Where(kvp => kvp.Value.Pipeline is ThreadPipeline.Dialogue or ThreadPipeline.Code or ThreadPipeline.Speech
                          && !kvp.Value.Internal
                          // Startup cache warm-ups, not conversations.
                          && !kvp.Key.StartsWith(LLMModule.WARMUP_KEY_PREFIX)
                          && (callerIsAdmin || kvp.Value.OwnerId == callerId)
                          && !hidden.Contains(kvp.Key))
            .Select(kvp =>
            {
                string? projectId   = ThreadProjects.TryGetValue(kvp.Key, out string? pid) ? pid : null;
                string? projectName = projectId is not null ? projectStore.Get(projectId)?.Name : null;
                return new ThreadEntry(kvp.Key, AgentName: null, IsInternal: false,
                    LastMessageAt: kvp.Value.LastMessageAt,
                    MessageCount: kvp.Value.History.Count(m => m is Prompt or LLM.Response),
                    State: kvp.Value.State.ToString().ToLowerInvariant(),
                    IsCodeMode: kvp.Value.Pipeline == ThreadPipeline.Code,
                    ProjectName: projectName, ProjectId: projectId,
                    Pipeline: kvp.Value.Pipeline.ToString().ToLowerInvariant(),
                    Title: kvp.Value.CustomTitle ?? kvp.Value.Title, OwnerName: OwnerNameFor(kvp.Value.OwnerId),
                    Status: ThreadStatusFor(kvp.Key), PersonaId: kvp.Value.PersonaId ?? PersonaStore.DefaultId,
                    DesktopBound: kvp.Value.DesktopBound, DesktopConnected: kvp.Value.DesktopConnected);
            })
            .ToList();

        // Same visibility rule as live threads: a guest's request never reads another user's entries.
        foreach (LLMModule.PersistedThreadInfo saved in Llm.ListPersistedThreads())
        {
            if (!callerIsAdmin && saved.OwnerId != callerId)
                continue;
            if (hidden.Contains(saved.Key))
                continue;
            bool savedIsCode = saved.Pipeline == nameof(ThreadPipeline.Code);
            Project? savedProject = ProjectOfSaved(saved.ProjectName, saved.FilesystemRoot);
            threads.Add(new ThreadEntry(saved.Key, AgentName: null, IsInternal: false, LastMessageAt: saved.LastMessageAt, MessageCount: 0,
                State: "expired", IsCodeMode: savedIsCode, ProjectName: savedProject?.Name, ProjectId: savedProject?.Id, Pipeline: saved.Pipeline.ToLowerInvariant(),
                Title: saved.CustomTitle ?? saved.Title, OwnerName: OwnerNameFor(saved.OwnerId)));
        }

        if (includeInternal)
        {
            HashSet<string> userKeys = new(threads.Select(t => t.Key), StringComparer.OrdinalIgnoreCase);
            IEnumerable<ThreadEntry> internalThreads = allThreads
                .Where(kvp => !userKeys.Contains(kvp.Key))
                .Select(kvp => new ThreadEntry(kvp.Key, kvp.Value.Pipeline.ToString(), IsInternal: true,
                    kvp.Value.LastMessageAt, kvp.Value.History.Count));
            threads.AddRange(internalThreads);
        }

        // Listed under the chat it belongs to, so the debug view can show it indented beneath its parent.
        if (includeInternal)
        {
            List<ThreadEntry> owned = new();
            void AddOwned(LLM.Thread parent)
            {
                foreach (LLM.Thread child in parent.Children.Where(c => c.Code is not null))
                {
                    owned.Add(new ThreadEntry(child.Key, child.OwnerAgent, IsInternal: true, child.LastMessageAt,
                        child.History.Count(m => m is Prompt or LLM.Response), State: child.State.ToString().ToLowerInvariant(),
                        ParentKey: parent.Key, Label: child.Label));
                    AddOwned(child);
                }
            }
            foreach (ThreadEntry t in threads.ToList())
                if (allThreads.TryGetValue(t.Key, out LLM.Thread? live))
                    AddOwned(live);
            threads.AddRange(owned);
        }

        return Ok(this.Page(threads.OrderByDescending(t => t.LastMessageAt).ToList()));
    }

    private static string HiddenFile(string? userId) =>
        Path.Combine(Paths.HiddenThreads, $"{(userId ?? "anon")}.json");

    private HashSet<string> LoadHiddenKeys(string? userId)
    {
        try
        {
            string file = HiddenFile(userId);
            if (!System.IO.File.Exists(file))
                return new(StringComparer.OrdinalIgnoreCase);
            return new HashSet<string>(JsonSerializer.Deserialize<List<string>>(System.IO.File.ReadAllText(file)) ?? new(), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ILoggerFactory>(HttpContext.RequestServices).CreateLogger("ARI.Threads").LogWarning(ex, "Failed to read hidden-keys file for user {User}; treating as empty", userId ?? "anon");
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    // Only hidden for this user; the thread stays saved and can be unhidden.
    [HttpPost("{id}/hide")]
    public IActionResult HideThread([FromRoute(Name = "id")] string threadKey, bool hide = true)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        string? selfId      = User.FindFirstValue(ClaimTypes.NameIdentifier);
        bool   callerAdmin  = User.IsAdmin();

        bool visible = Llm.Threads.TryGetValue(threadKey, out LLM.Thread? live) && CanAccessThread(live);
        if (!visible)
            foreach (LLMModule.PersistedThreadInfo saved in Llm.ListPersistedThreads())
                if (saved.Key == threadKey && (callerAdmin || saved.OwnerId == selfId))
                {
                    visible = true;
                    break;
                }
        if (!visible)
            return NotFound();

        HashSet<string> hidden = LoadHiddenKeys(selfId);
        if (hide)
            hidden.Add(threadKey);
        else
            hidden.Remove(threadKey);
        SaveHiddenKeys(selfId, hidden);
        return Ok(new { ok = true, hidden = hide });
    }

    // A custom title also stops auto-renaming.
    [HttpPut("{id}/title")]
    public IActionResult RenameThread([FromRoute(Name = "id")] string threadKey, [FromBody] RenameThreadRequest req)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");

        string? title = req?.Title;
        if (!string.IsNullOrWhiteSpace(title))
            title = title.Trim();
        if (string.IsNullOrWhiteSpace(title))
            return BadRequest(new { error = "title must be a non-empty string." });

        // Handles live and saved threads alike, and broadcasts the update itself.
        bool ok = Llm.SetCustomTitle(threadKey, title);
        if (!ok)
            return NotFound(new { error = "Thread not found." });
        return Ok(new { ok = true, title });
    }

    public sealed record RenameThreadRequest(string? Title);

    private static void SaveHiddenKeys(string? userId, HashSet<string> keys)
    {
        string dir = Paths.HiddenThreads;
        Directory.CreateDirectory(dir);
        System.IO.File.WriteAllText(HiddenFile(userId), JsonSerializer.Serialize(keys.ToList()));
    }

    [HttpPost]
    public IActionResult NewThread([FromBody] NewThreadRequest? req = null)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        if (req?.Context is { Length: > MAX_API_CONTEXT_CHARS })
            return BadRequest(new { error = $"context is too long ({MAX_API_CONTEXT_CHARS} characters at most)." });
        string key = $"{(req?.Desktop == true ? "client" : "web")}-{Guid.NewGuid():N}";
        // Anything else is reported as not found, so a guess at someone else's project learns nothing.
        Project? project = null;
        if (!string.IsNullOrWhiteSpace(req?.ProjectId))
        {
            project = projectStore.Get(req.ProjectId);
            if (project is null || !CanUseProject(project))
                return NotFound(new { error = "Project not found." });
            projectStore.BindThread(key, req!.ProjectId!);
        }
        // Registered now so the sidebar sees the thread before the first message.
        string? choice = req?.Pipeline is { Length: > 0 } picked ? picked
            : project?.ChatPipeline is { Length: > 0 } fromProject && !fromProject.Equals("auto", StringComparison.OrdinalIgnoreCase) ? fromProject
            : null;
        if (Enum.TryParse(choice, ignoreCase: true, out ThreadPipeline selected) && !int.TryParse(choice, out _)
            && selected is ThreadPipeline.Dialogue or ThreadPipeline.Code or ThreadPipeline.Speech)
            Llm.ForcePipeline(key, selected);
        else if (choice is { Length: > 0 } graphId && Llm.ReplyPipelines().Any(p => p.Id.Equals(graphId, StringComparison.OrdinalIgnoreCase)))
        {
            Llm.GetOrCreateDialogueThread(key);
            Llm.SetThreadPipeline(key, graphId);
        }
        else if (project is not null && ProjectCodeRules.RunsAsCode(project))
            Llm.ForceCodeThread(key);
        else
            Llm.GetOrCreateDialogueThread(key);
        // Stamped now, not on the first message, or a guest's own empty thread wouldn't be in their list.
        if (Llm.Threads.TryGetValue(key, out LLM.Thread? created))
        {
            created.HasMemoryAccess = User.IsAdmin();
            created.OwnerId ??= User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!string.IsNullOrWhiteSpace(req?.Context))
                created.ApiContext = req.Context.Trim();
        }
        bool isCodeMode = Llm.Threads.TryGetValue(key, out LLM.Thread? made) && made.Pipeline == ThreadPipeline.Code;
        return Ok(new { key, isCodeMode });
    }

    [HttpGet("~/api/v1/pipelines")]
    public IActionResult GetPipelines()
    {
        List<object> list = [new { id = "dialogue", label = "Default" }, new { id = "code", label = "Code" }];
        if (Modules.Voice is not null)
            list.Add(new { id = "speech", label = "Talk" });
        foreach ((string id, string name) in Llm?.ReplyPipelines() ?? [])
            if (!id.Equals("default", StringComparison.OrdinalIgnoreCase))
                list.Add(new { id, label = name });
        return Ok(list);
    }

    public sealed record SetPipelineRequest(string? Pipeline);

    [HttpPut("{id}/pipeline")]
    public IActionResult SetPipeline([FromRoute(Name = "id")] string threadKey, [FromBody] SetPipelineRequest req)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        if (!Llm.Threads.TryGetValue(threadKey, out LLM.Thread? thread))
            return NotFound();
        if (!CanAccessThread(thread))
            return StatusCode(StatusCodes.Status403Forbidden);
        string? id = req?.Pipeline;
        if (string.IsNullOrWhiteSpace(id))
            return BadRequest(new { error = "pipeline is required." });
        if (id.Equals("code", StringComparison.OrdinalIgnoreCase))
            Llm.ForcePipeline(threadKey, ThreadPipeline.Code);
        else if (id.Equals("speech", StringComparison.OrdinalIgnoreCase))
        {
            if (Modules.Voice is null)
                return BadRequest(new { error = "Talk needs the Voice module, which is turned off." });
            Llm.ForcePipeline(threadKey, ThreadPipeline.Speech);
        }
        else
        {
            if (id.Equals("dialogue", StringComparison.OrdinalIgnoreCase))
                id = "default";
            Llm.ForcePipeline(threadKey, ThreadPipeline.Dialogue);
            if (!Llm.SetThreadPipeline(threadKey, id))
                return NotFound(new { error = $"No pipeline '{id}' can run." });
        }
        return Ok(new { ok = true });
    }

    // The polling endpoint for streaming threads.
    [HttpGet("{id}")]
    public IActionResult GetThread([FromRoute(Name = "id")] string threadKey)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");

        bool expired = false;
        if (!Llm.Threads.TryGetValue(threadKey, out LLM.Thread? thread))
        {
            // An expired thread kept by Persistent Threads, rebuilt here for viewing.
            thread = Llm.LoadPersistedForView(threadKey);
            if (thread is null)
                return NotFound();
            expired = true;
        }

        if (!CanAccessThread(thread))
            return StatusCode(StatusCodes.Status403Forbidden);

        return Ok(new
        {
            key           = threadKey,
            state         = expired ? "expired" : thread.State.ToString().ToLowerInvariant(),
            pipeline      = thread.GraphId ?? thread.Pipeline.ToString().ToLowerInvariant(),
            // The graph name survives a hand-off to the Coder, so it can't tell a Code conversation apart; this can.
            isCodeMode    = thread.Pipeline == ThreadPipeline.Code,
            isInternal    = thread.Internal,
            isProcessing  = !expired && Llm.IsThreadProcessing(threadKey),
            lastMessageAt = thread.LastMessageAt,
        });
    }

    [HttpGet("~/api/v1/admin/debug/threads/{id}")]
    public IActionResult GetThreadDebug([FromRoute(Name = "id")] string threadKey)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");

        if (!Llm.Threads.TryGetValue(threadKey, out LLM.Thread? thread))
        {
            // An agent's sub-thread hangs off its parent as "{parent}:{code}".
            thread = null;
            LLM.Thread? Find(LLM.Thread t) => t.Children.Select(c => string.Equals(c.Key, threadKey, StringComparison.OrdinalIgnoreCase) ? c : Find(c)).FirstOrDefault(c => c is not null);
            foreach (LLM.Thread root in Llm.Threads.Values)
                if ((thread = Find(root)) is not null)
                    break;
            // The list also shows saved chats that have left memory; their full trace is on disk.
            thread ??= Llm.LoadPersistedForView(threadKey);
            if (thread is null)
                return NotFound();
        }

        return Ok(SerializeDebugThread(thread));
    }

    // Test only: a fixed transcript with no LLM call, so Engram can be run again and again on the same input.
    [HttpPost("~/api/v1/admin/debug/threads/{id}/seed")]
    public IActionResult SeedDebugHistory([FromRoute(Name = "id")] string threadKey, [FromBody] List<SeedTurn> turns)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");

        LLM.Thread thread = Llm.GetOrCreateDialogueThread(threadKey);
        DateTime t = DateTime.Now.AddMinutes(-turns.Count);
        foreach (SeedTurn turn in turns)
        {
            t = t.AddMinutes(1);
            ThreadItem item = turn.Speaker.Equals("ari", StringComparison.OrdinalIgnoreCase)
                ? new Response { State = State.Complete, Content = ContentBlock.Parse(turn.Text), Timestamp = t }
                : new Prompt { Text = turn.Text, AuthorName = turn.AuthorName ?? "User", Timestamp = t };
            thread.History.Add(item);
        }
        return Ok(new { threadKey, added = turns.Count });
    }

    public record SeedTurn(string Speaker, string Text, string? AuthorName = null);

    // Test only: never touches Save.
    [HttpPost("~/api/v1/admin/debug/threads/{id}/extractOnly")]
    public async Task<IActionResult> DebugExtractOnly([FromRoute(Name = "id")] string threadKey)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        List<(string Entity, bool IsNew, string Excerpt, bool Sensitive)> entities = await Llm.DebugExtractOnly(threadKey);
        return Ok(entities.Select(e => new { e.Entity, e.IsNew, e.Excerpt, e.Sensitive }));
    }

    // Includes finished sweeps and other threads no longer in the live registry.
    [HttpGet("~/api/v1/admin/debug/sessions")]
    public IActionResult GetDebugSessions()
    {
        List<SessionRecorder.DiskSession> sessions = SessionRecorder.ListTodaysSessions();
        return Ok(this.Page(sessions.Select(s => new { stem = s.Stem, bytes = s.Bytes }).ToList()));
    }

    [HttpGet("~/api/v1/admin/debug/sessions/{id}")]
    public IActionResult GetDebugSession([FromRoute(Name = "id")] string stem)
    {
        List<Dictionary<string, object?>>? lines = SessionRecorder.ReadSessionFile(stem);
        if (lines is null)
            return NotFound();
        return Ok(lines);
    }

    private static object SerializeDebugThread(LLM.Thread thread) => new
    {
        key        = thread.Key,
        label      = thread.Label,
        isInternal = thread.Internal,
        pipeline   = thread.GraphId ?? thread.Pipeline.ToString().ToLowerInvariant(),
        state      = thread.State.ToString().ToLowerInvariant(),
        history    = thread.History.Select(DebugItem).ToList(),
        code       = thread.Code,
        children   = thread.Children.Select(SerializeDebugThread).ToList(),
    };

    private static object DebugItem(ThreadItem item)
        => item is Response r
            ? new
            {
                type                      = "ariResponse",
                timestamp                 = r.Timestamp,
                state                     = r.State.ToString().ToLowerInvariant(),
                content                   = r.ContentText,
                isStreaming               = r.IsStreamingJson,
                thinkingSeconds           = r.ThinkingSeconds,
                appraisalGrade            = r.AppraisalGrade,
                appraisalSeconds          = r.AppraisalSeconds,
                recallNotes               = r.RecallNotes,
                contextSummary            = r.ContextSummary,
                completionTokens          = r.Data.CompletionTokens,
                outputTokenLimit          = r.Data.OutputTokenLimit,
                promptTokens              = r.Data.PromptTokens,
                contextTokenLimit         = r.Data.ContextTokenLimit,
                estimatedTextPromptTokens = r.Data.EstimatedTextPromptTokens,
                hadImageAttachments       = r.Data.HadImageAttachments,
                imageTokenLimit           = r.Data.ImageTokenLimit,
                debugRequestJson          = r.Data.DebugRequestJson,
                debugResponseText         = r.Data.DebugResponseText,
                reasoning                 = r.Reasoning,
                trace                     = r.Trace,
            }
            : (object)item;

    // Streaming responses are included so watching clients can render the reply as it grows.
    [HttpGet("{id}/messages")]
    public IActionResult GetMessages([FromRoute(Name = "id")] string threadKey, [FromQuery] bool raw = false)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");

        LLM.Thread? histThread = FindThread(threadKey) ?? Llm.LoadPersistedForView(threadKey);
        if (histThread is not null && !CanAccessThread(histThread))
            return StatusCode(StatusCodes.Status403Forbidden);
        List<ThreadItem> items = raw
            ? (histThread?.History ?? new())
            : (histThread?.History ?? new())
                .Where(i => i.IsVisible && i is not Response { State: State.Cancelled })
                .ToList();

        return Ok(this.Page(items));
    }

    [HttpGet("{id}/export")]
    public IActionResult ExportLog([FromRoute(Name = "id")] string threadKey)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        LLM.Thread? exportThread = FindThread(threadKey) ?? Llm.LoadPersistedForView(threadKey);
        if (exportThread is not null && !CanAccessThread(exportThread))
            return StatusCode(StatusCodes.Status403Forbidden);
        List<ThreadItem> items = exportThread?.History ?? new();
        string log = string.Join("\n\n", items.Select(i => i.ToString()));
        byte[] bytes = Encoding.UTF8.GetBytes(log);
        return File(bytes, "text/plain", $"ari-{threadKey}-{DateTime.Now:yyyyMMdd-HHmm}.txt");
    }

    // One connection per client covers every thread.
    [HttpGet("~/api/v1/events")]
    public async Task Events(CancellationToken cancellationToken)
    {
        Response.Headers[HeaderNames.ContentType]  = "text/event-stream";
        Response.Headers[HeaderNames.CacheControl] = "no-cache";
        Response.Headers["X-Accel-Buffering"]      = "no";

        if (Llm is null)
        {
            await Response.WriteAsync("data: {\"error\":\"not ready\"}\n\n", cancellationToken);
            return;
        }

        bool   evtCallerIsAdmin = User.IsAdmin();
        string? evtCallerId     = evtCallerIsAdmin ? null : User.FindFirstValue(ClaimTypes.NameIdentifier);

        Channel<AppEvent> channel = Channel.CreateUnbounded<AppEvent>(new UnboundedChannelOptions { SingleReader = true });
        using IDisposable sub = Llm.Subscribe(channel);

        while (!cancellationToken.IsCancellationRequested)
        {
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(WATCH_WAIT_SECONDS));

            AppEvent? evt;
            try { evt = await channel.Reader.ReadAsync(timeoutCts.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await Response.WriteAsync(": ping\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
                continue;
            }

            // A call rings only the person it is for, not every admin.
            if (evt.Type is "incomingCall" or "callEnded" && evt.OwnerId != User.FindFirstValue(ClaimTypes.NameIdentifier))
                continue;

            // Guests only receive events for threads they own.
            if (!evtCallerIsAdmin)
            {
                Llm.Threads.TryGetValue(evt.ThreadKey, out LLM.Thread? evtThread);
                string? evtOwner = evtThread?.OwnerId ?? evt.OwnerId;
                if (evtOwner is null || evtOwner != evtCallerId)
                    continue;
            }

            string payload = JsonSerializer.Serialize(evt, sseJson);
            await Response.WriteAsync($"data: {payload}\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }
    }

    [HttpGet("{id}/watch")]
    public async Task Watch([FromRoute(Name = "id")] string threadKey, CancellationToken cancellationToken)
    {
        Response.Headers[HeaderNames.ContentType]  = "text/event-stream";
        Response.Headers[HeaderNames.CacheControl] = "no-cache";
        Response.Headers["X-Accel-Buffering"]      = "no";

        if (Llm is null)
        {
            await Response.WriteAsync("data: {\"error\":\"not ready\"}\n\n", cancellationToken);
            return;
        }

        if (Llm.Threads.TryGetValue(threadKey, out LLM.Thread? watchThread) && !CanAccessThread(watchThread))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        Channel<bool?> channel = Channel.CreateUnbounded<bool?>(new UnboundedChannelOptions { SingleReader = true });
        using IDisposable watchHandle = Llm.WatchThread(threadKey, channel);

        // So the client can sync the moment it connects.
        await SendWatchEvent(threadKey, cancellationToken);

        while (!cancellationToken.IsCancellationRequested)
        {
            // A keep-alive ping either way stops proxies closing an idle stream.
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(WATCH_WAIT_SECONDS));

            bool? signal;
            try
            {
                signal = await channel.Reader.ReadAsync(timeoutCts.Token);
                while (channel.Reader.TryRead(out _)) { }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await Response.WriteAsync(": ping\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
                continue;
            }

            if (signal is null)
            {
                await Response.WriteAsync("data: {\"deleted\":true}\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
                return;
            }

            await SendWatchEvent(threadKey, cancellationToken);
        }
    }

    private string ThreadStatusFor(string threadKey)
    {
        string phase = Llm?.GetThreadPhase(threadKey) switch
        {
            ThreadPhase.Prefilling  => "prefilling",
            ThreadPhase.Thinking    => "thinking",
            ThreadPhase.Typing      => "typing",
            ThreadPhase.Researching => "researching",
            ThreadPhase.Generating  => "generating",
            ThreadPhase.Waiting     => "waiting",
            ThreadPhase.Working     => "working",
            _                               => (Llm?.IsThreadProcessing(threadKey) ?? false) ? "prefilling" : "idle",
        };
        return phase != "idle" ? phase
             : (Llm?.IsEngramSweeping(threadKey) ?? false) ? "remembering"
             : "idle";
    }

    private async Task SendWatchEvent([FromRoute(Name = "id")] string threadKey, CancellationToken ct)
    {
        // Remembering is reported separately, so a reply can show as done while Engram still works.
        bool remembering = Llm?.IsEngramSweeping(threadKey) ?? false;
        int? rememberingAt = remembering ? Llm?.EngramSweepingAt(threadKey) : null;
        string status = ThreadStatusFor(threadKey);
        bool isCodeMode = Llm?.Threads.TryGetValue(threadKey, out LLM.Thread? wt) == true && wt?.Pipeline == ThreadPipeline.Code;
        object? approval = ToolApprovals.Get(threadKey) is { } pending
            ? new { id = pending.Id, title = pending.Title, command = pending.Command,
                    segment = pending.Segment is { } seg ? new { text = seg.Text, key = seg.Key, tier = seg.Tier.ToString().ToLowerInvariant(), reason = seg.Reason, threadScoped = seg.ThreadScoped } : null }
            : null;
        string payload  = JsonSerializer.Serialize(new { status, remembering, rememberingAt, isCodeMode, approval });
        await Response.WriteAsync($"data: {payload}\n\n", ct);
        await Response.Body.FlushAsync(ct);
    }

    // 404 if it's no longer waiting.
    [HttpPost("{id}/approvals/{approvalId}")]
    public IActionResult AnswerApproval([FromRoute(Name = "id")] string threadKey, [FromRoute(Name = "approvalId")] string id, [FromBody] ApprovalAnswer body)
    {
        // Older clients send only allow (true/false).
        ApprovalDecision decision = body?.Decision?.ToLowerInvariant() switch
        {
            "always" or "whitelist" => ApprovalDecision.Always,
            "allow" => ApprovalDecision.Allow,
            "deny" => ApprovalDecision.Deny,
            _ => body?.Allow == true ? ApprovalDecision.Allow : ApprovalDecision.Deny,
        };
        return ToolApprovals.Resolve(threadKey, id, decision) ? Ok() : NotFound();
    }
    /// ##########################


    /// ##########################
    ///     The conversation's browser, shown live in the chat window
    /// ##########################

    private bool CanSeeBrowser(string key) => Llm is not null && Llm.Threads.TryGetValue(key, out LLM.Thread? t) && t.IsAdminChat && CanAccessThread(t);

    [HttpGet("{id}/browser")]
    public IActionResult BrowserStatus([FromRoute(Name = "id")] string threadKey)
    {
        if (!CanSeeBrowser(threadKey))
            return NotFound();
        BrowserHost.Session? s = BrowserHost.SessionOf(threadKey);
        if (s is null)
            return Ok(new { open = false });
        return Ok(new { open = true, waiting = s.Handover is not null, prompt = s.Prompt, tabs = s.Tabs.Select(t => t.Url).ToArray(), active = s.Active,
            shown = s.Shown is { } page ? s.Tabs.IndexOf(page) : s.Active, read = BrowserHost.ReadPages(s) });
    }

    [HttpGet("{id}/browser/screen")]
    public async Task<IActionResult> BrowserScreen([FromRoute(Name = "id")] string threadKey)
    {
        if (!CanSeeBrowser(threadKey))
            return NotFound();
        try
        {
            return await BrowserHost.Snapshot(threadKey) is { } shot ? File(shot.Jpeg, "image/jpeg") : NotFound();
        }
        catch { return StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    // Server-sent events, one JPEG frame per event, for as long as the pane is open. With fields=true a "page" event also says
    // the address and which boxes are in view, each time they change.
    [HttpGet("{id}/browser/stream")]
    public async Task BrowserStream([FromRoute(Name = "id")] string threadKey, CancellationToken cancellationToken, [FromQuery] bool fields = false)
    {
        if (!CanSeeBrowser(threadKey))
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        Response.Headers[HeaderNames.ContentType]  = "text/event-stream";
        Response.Headers[HeaderNames.CacheControl] = "no-cache";
        Response.Headers["X-Accel-Buffering"]      = "no";
        await BrowserHost.Stream(threadKey, async jpeg =>
        {
            await Response.WriteAsync($"data: {Convert.ToBase64String(jpeg)}\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }, !fields ? null : async page =>
        {
            await Response.WriteAsync($"event: page\ndata: {page}\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }, cancellationToken);
    }

    private bool IsWorking(string key) => Llm!.Threads[key].State == LLM.ThreadState.Streaming;

    public record BrowserInput(string Kind, double X = 0, double Y = 0, string? Text = null, double DeltaY = 0, int Count = 1,
        BrowserTouch[]? Touches = null, bool Tap = false, string? Field = null, int[]? Options = null);

    // Coordinates are shares of the picture, 0 to 1. Kind "touch" passes fingers on (Touches), "choose" sets a dropdown or date (Field).
    [HttpPost("{id}/browser/input")]
    public async Task<IActionResult> BrowserSend([FromRoute(Name = "id")] string threadKey, [FromBody] BrowserInput body)
    {
        if (!CanSeeBrowser(threadKey))
            return NotFound();
        try
        {
            if (body.Kind == "touch")
                return Ok(new { typing = await BrowserHost.Fingers(threadKey, body.Touches ?? [], body.Tap, IsWorking(threadKey)), selected = "" });
            if (body.Kind == "choose")
            {
                await BrowserHost.Choose(threadKey, body.Field ?? "", body.Text ?? "", body.Options ?? []);
                return Ok(new { typing = false, selected = "" });
            }
            (bool typing, string selected) = await BrowserHost.Input(threadKey, body.Kind, body.X, body.Y, body.Text ?? "", body.DeltaY, body.Count, IsWorking(threadKey));
            return Ok(new { typing, selected });
        }
        catch (Exception e)
        {
            return BadRequest(new { error = e.Message });
        }
    }

    public record BrowserSize(int Width, int Height, double Scale = 1);

    [HttpPost("{id}/browser/size")]
    public async Task<IActionResult> BrowserResize([FromRoute(Name = "id")] string threadKey, [FromBody] BrowserSize body)
    {
        if (!CanSeeBrowser(threadKey))
            return NotFound();
        await BrowserHost.Resize(threadKey, body.Width, body.Height, body.Scale);
        return Ok();
    }

    // Every open tab with its title, for the page grid. A tab's id stays the same while others close.
    [HttpGet("{id}/browser/tabs")]
    public async Task<IActionResult> BrowserTabs([FromRoute(Name = "id")] string threadKey)
        => CanSeeBrowser(threadKey) ? Ok(await BrowserHost.OpenTabs(threadKey)) : NotFound();

    [HttpGet("{id}/browser/tabs/{tab}/picture")]
    public async Task<IActionResult> BrowserTabPicture([FromRoute(Name = "id")] string threadKey, string tab)
    {
        if (!CanSeeBrowser(threadKey))
            return NotFound();
        try { return await BrowserHost.Picture(threadKey, tab) is { } jpeg ? File(jpeg, "image/jpeg") : NotFound(); }
        catch { return StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    public record BrowserTab(int Index = -1, string? Url = null, bool Close = false, string? Id = null);

    // Index or Id picks an open tab; Url opens a page she read, or goes to its tab if it has one. Close with a Url takes it
    // off the list of pages she read.
    [HttpPost("{id}/browser/tab")]
    public async Task<IActionResult> BrowserPickTab([FromRoute(Name = "id")] string threadKey, [FromBody] BrowserTab body)
    {
        if (!CanSeeBrowser(threadKey))
            return NotFound();
        if (body is { Close: true, Url: { } read })
        {
            BrowserHost.Forget(threadKey, read);
            return Ok();
        }
        bool done = body.Close ? await BrowserHost.CloseTabAt(threadKey, body.Index, body.Id ?? "")
                               : await BrowserHost.Show(threadKey, body.Index, body.Id ?? "", body.Url ?? "", IsWorking(threadKey));
        return done ? Ok() : NotFound();
    }

    [HttpPost("{id}/browser/done")]
    public IActionResult BrowserDone([FromRoute(Name = "id")] string threadKey)
        => CanSeeBrowser(threadKey) && BrowserHost.FinishHandover(threadKey) ? Ok() : NotFound();

    [HttpPost("{id}/browser/close")]
    public async Task<IActionResult> BrowserClose([FromRoute(Name = "id")] string threadKey)
    {
        if (!CanSeeBrowser(threadKey))
            return NotFound();
        await BrowserHost.Close(threadKey);
        return Ok();
    }

    [HttpPost("~/api/v1/commands")]
    public async Task<IActionResult> RunCommand([FromBody] CommandRequest req)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        if (string.IsNullOrWhiteSpace(req.Input))
            return BadRequest("Input is required.");
        if (req.ThreadKey is not null)
        {
            // The same rule as every thread route.
            if (Llm.Threads.TryGetValue(req.ThreadKey, out LLM.Thread? target)) { if (!CanAccessThread(target)) return StatusCode(StatusCodes.Status403Forbidden); }
            else if (Llm.GetPersistedInfo(req.ThreadKey) is { } savedThread) { if (!CanAccessOwner(savedThread.OwnerId)) return StatusCode(StatusCodes.Status403Forbidden); }
            else if (!User.IsAdmin() && !Auth.ThreadAccess.IsClientKey(req.ThreadKey))
                return StatusCode(StatusCodes.Status403Forbidden);
        }

        bool isMaster = User.FindFirstValue(ClaimTypes.NameIdentifier) == Shared.MasterUserId;
        string? result = await Llm.HandleCommand(req.ThreadKey, req.Input, isMaster);
        if (result is null)
            return BadRequest(new { error = $"Unknown command: {req.Input}" });
        return Ok(new { result });
    }
    /// ##########################


    /// ##########################
    ///     Attachments
    /// ##########################
    private static readonly HashSet<string> imageMimes = new(StringComparer.OrdinalIgnoreCase)
        { "image/jpeg", "image/png", "image/gif", "image/webp", "image/bmp" };

    private static readonly HashSet<string> binaryMimes = new(StringComparer.OrdinalIgnoreCase)
        { "application/pdf", "application/zip", "application/x-zip-compressed",
          "application/octet-stream", "application/x-rar-compressed", "application/x-7z-compressed",
          "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
          "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
          "application/vnd.openxmlformats-officedocument.presentationml.presentation",
          "application/msword", "application/vnd.ms-excel", "application/vnd.ms-powerpoint" };

    [HttpPost("{id}/files")]
    [RequestSizeLimit(100L * 1024 * 1024)]
    public async Task<IActionResult> AddAttachment([FromRoute(Name = "id")] string threadKey, IFormFile file)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        if (file is null || file.Length == 0)
            return BadRequest("No file provided.");

        // Only the file's own name is used: a client can send "../../x" or a full path.
        string fileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." || ProjectStore.IsProtectedPath(fileName))
            return BadRequest("The file has no usable name.");

        string mime = file.ContentType ?? "application/octet-stream";
        bool isZip  = mime is "application/zip" or "application/x-zip-compressed"
                   || fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        string targetDir = UploadDir(threadKey);
    /// ##########################


        /// ##########################
        ///     Zip: extract each text file into the target directory
        /// ##########################
        if (isZip)
        {
            using MemoryStream zipStream = new();
            await file.CopyToAsync(zipStream);
            zipStream.Position = 0;

            List<string> extracted = new();
            List<string> skipped   = new();

            string targetRoot = Path.GetFullPath(targetDir);
            using ZipArchive archive = new(zipStream, ZipArchiveMode.Read);
            // A small zip can unpack to something enormous.
            if (archive.Entries.Count > MAX_ZIP_ENTRIES || archive.Entries.Sum(e => e.Length) > MAX_ZIP_UNPACKED_BYTES)
                return BadRequest(new { error = "That zip is too big to unpack (5000 files or 200 MB at most)." });
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue;
                if (entry.Name.StartsWith('.'))
                    continue;
                if (IsSkippedZipPath(entry.FullName))
                    continue;

                // A crafted entry like "../../x" would escape the folder (zip slip).
                string destPath = Path.GetFullPath(Path.Combine(targetRoot, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!destPath.StartsWith(targetRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) || ProjectStore.PassesThroughLink(targetRoot, destPath))
                {
                    skipped.Add(entry.FullName);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                using FileStream fs = System.IO.File.Create(destPath);
                await entry.Open().CopyToAsync(fs);
                extracted.Add(entry.FullName);
            }

            return Ok(new { zip = fileName, extracted, skipped });
        }
        /// ##########################


        /// ##########################
        ///     Normal single file
        /// ##########################
        // Binary, but Ari reads them with read_file and read_document.
        string ext = Path.GetExtension(fileName);
        bool readableDocument = ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)
                             || ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase);
        if (binaryMimes.Contains(mime) && !readableDocument)
            return StatusCode(StatusCodes.Status415UnsupportedMediaType, new { error = $"{Path.GetExtension(fileName).TrimStart('.').ToUpper()} files cannot be attached — binary formats are not supported." });

        Directory.CreateDirectory(targetDir);
        string fileDest = Path.Combine(targetDir, fileName);
        if (ProjectStore.PassesThroughLink(targetDir, fileDest))
            return BadRequest(new { error = "That file name is not allowed." });
        await using FileStream destFs = System.IO.File.Create(fileDest);
        await file.CopyToAsync(destFs);
        pendingFileNotes.GetOrAdd(threadKey, _ => new()).Add(fileName);
        BrainFeed.QueueUploads(threadKey, [fileDest]);

        return Ok(new { name = fileName });
        /// ##########################
    }

    // Where a thread's uploaded files go: its project folder, or its own scratchpad.
    private string UploadDir(string threadKey) =>
        FindThread(threadKey)?.FilesystemRoot is { } root && !root.StartsWith(Paths.ServerDir("Scratchpad"), StringComparison.OrdinalIgnoreCase)
            ? root
            : Paths.ScratchpadDir(threadKey);

    private static bool IsSkippedZipPath(string fullName) =>
        ProjectStore.IsProtectedPath(fullName) ||
        fullName.Contains("/bin/",        StringComparison.OrdinalIgnoreCase) ||
        fullName.Contains("/obj/",        StringComparison.OrdinalIgnoreCase) ||
        fullName.Contains("/node_modules/",StringComparison.OrdinalIgnoreCase) ||
        fullName.Contains("/.git/",       StringComparison.OrdinalIgnoreCase) ||
        fullName.Contains("/.vs/",        StringComparison.OrdinalIgnoreCase) ||
        fullName.StartsWith("__MACOSX/",  StringComparison.OrdinalIgnoreCase);

    [HttpDelete("{id}/files")]
    public IActionResult RemoveFile([FromRoute(Name = "id")] string threadKey, [FromQuery] string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest("path is required.");

        string rootAbs = Path.GetFullPath(FindThread(threadKey)?.FilesystemRoot ?? Paths.ScratchpadDir(threadKey));
        string absPath = Path.GetFullPath(Path.Combine(rootAbs, path));
        // Without the trailing separator "/x/Foo" would also accept "/x/Foo-secret".
        if (!absPath.StartsWith(rootAbs.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || ProjectStore.IsProtectedPath(Path.GetRelativePath(rootAbs, absPath))
            || ProjectStore.PassesThroughLink(rootAbs, absPath))
            return BadRequest("Access denied.");

        if (System.IO.File.Exists(absPath))
            System.IO.File.Delete(absPath);
        return Ok();
    }

    [HttpGet("{id}/files")]
    public IActionResult GetAttachments([FromRoute(Name = "id")] string threadKey)
    {
        static bool IsImageExt(string ext) => ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp";

        string scratchpad = Paths.ScratchpadDir(threadKey);
        string fileRoot   = FindThread(threadKey)?.FilesystemRoot ?? scratchpad;

        IEnumerable<object> diskFiles = Directory.Exists(fileRoot)
            ? Directory.GetFiles(fileRoot, "*", SearchOption.AllDirectories)
                       .Where(p => !ProjectStore.IsProtectedPath(Path.GetRelativePath(fileRoot, p)) && !ProjectStore.PassesThroughLink(fileRoot, p))
                       .OrderByDescending(System.IO.File.GetLastWriteTimeUtc).ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                       .Select(p =>
                       {
                           string rel = Path.GetRelativePath(fileRoot, p);
                           string ext = Path.GetExtension(p).ToLowerInvariant();
                           bool isImg = IsImageExt(ext);
                           string url = $"/api/v1/threads/{Uri.EscapeDataString(threadKey)}/files/content?path={Uri.EscapeDataString(rel)}";
                           return (object)new { Name = rel, Url = url, IsImage = isImg };
                       })
            : Enumerable.Empty<object>();

        return Ok(this.Page(diskFiles.ToList()));
    }

    /// ##########################
    ///     Promote scratchpad to project
    /// ##########################
    [HttpPost("{id}/promote")]
    public IActionResult PromoteToProject([FromRoute(Name = "id")] string threadKey, [FromBody] PromoteToProjectRequest req)
    {
        if (string.IsNullOrWhiteSpace(req?.Name))
            return BadRequest(new { error = "Name is required." });

        string scratchpadDir = Paths.ScratchpadDir(threadKey);
        LLM.Thread? thread = FindThread(threadKey);
        string? currentRoot = thread?.FilesystemRoot;

        // Only scratchpad threads can be promoted, not ones already bound to a project.
        if (currentRoot is null || !currentRoot.StartsWith(scratchpadDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(scratchpadDir))
                return BadRequest(new { error = "No scratchpad to promote." });
        }

        if (Modules.Projects is not { } svc)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Project service not available." });

        ProjectSummary? summary = svc.Create(req.Name.Trim(), req.Category, "ServerFs");
        if (summary is null)
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Failed to create project record." });

        Project? project = projectStore.Get(summary.Id);
        // The project belongs to whoever made it, so a guest keeps access to their promoted files.
        if (project is not null && int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int promoterId) && !User.IsAdmin())
        {
            projectStore.Update(project with { OwnerId = promoterId });
            project = projectStore.Get(summary.Id);
        }
        if (project?.RootPath is not { } destDir)
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Project has no server root." });

        if (Directory.Exists(scratchpadDir))
        {
            // CreateServerFolder may already have made it, and Move needs it gone.
            if (Directory.Exists(destDir))
                Directory.Delete(destDir, recursive: true);
            Directory.Move(scratchpadDir, destDir);
        }

        // So the file tools keep working.
        svc.BindThread(threadKey, summary.Id);

        return Ok(new { projectId = summary.Id, name = summary.Name });
    }
    /// ##########################


    /// ##########################
    ///     Rebind to a project
    /// ##########################
    // Every open client hears it as threadBound, the same as when Ari binds one herself.
    [HttpPut("{id}/project")]
    public IActionResult SetThreadProject([FromRoute(Name = "id")] string threadKey, [FromBody] SetThreadProjectRequest? req)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        if (string.IsNullOrWhiteSpace(req?.ProjectId))
        {
            projectStore.ThreadProjects.TryRemove(threadKey, out _);
            Llm.UnbindProjectContext(threadKey);
            Llm.BroadcastThreadBound(threadKey, "");
            return Ok(new { projectId = (string?)null });
        }
        Project? project = projectStore.Get(req.ProjectId);
        if (project is null || !CanUseProject(project))
            return NotFound(new { error = "Project not found." });
        if (Modules.Projects is not { } svc)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Project service not available." });
        if (Llm.Threads.TryGetValue(threadKey, out LLM.Thread? chat) && chat.DesktopConnected)
            return Conflict(new { error = "This chat is linked to a folder on your computer, so it can't be moved to a server project." });
        if (!svc.BindThread(threadKey, project.Id))
            return NotFound(new { error = "Project not found." });
        return Ok(new { projectId = project.Id });
    }
    /// ##########################


    /// ##########################
    ///     Message Attachments (ephemeral — cleared after send)
    /// ##########################
    [HttpPost("{id}/messageAttachments")]
    [RequestSizeLimit(25L * 1024 * 1024)]
    public async Task<IActionResult> AddMessageAttachment([FromRoute(Name = "id")] string threadKey, IFormFile file)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        if (file is null || file.Length == 0)
            return BadRequest("No file provided.");

        string fileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." || ProjectStore.IsProtectedPath(fileName))
            return BadRequest("The file has no usable name.");

        string mime    = file.ContentType ?? "application/octet-stream";
        bool   isImage = imageMimes.Contains(mime);

        if (!isImage && binaryMimes.Contains(mime))
            return StatusCode(StatusCodes.Status415UnsupportedMediaType, new { error = $"{Path.GetExtension(fileName).TrimStart('.').ToUpper()} files are not supported — only images and plain text files can be attached to a message." });

        string content;
        if (isImage)
        {
            using MemoryStream ms = new();
            await file.CopyToAsync(ms);
            content = Convert.ToBase64String(ms.ToArray());
        }
        else
        {
            using StreamReader reader = new(file.OpenReadStream());
            content = await reader.ReadToEndAsync();
        }

        // Large text files go to the scratchpad rather than into the prompt.
        if (!isImage && content.Length > MAX_INLINE_TEXT_CHARS)
        {
            Directory.CreateDirectory(Paths.ScratchpadDir(threadKey));
            string destPath = Path.Combine(Paths.ScratchpadDir(threadKey), fileName);
            if (ProjectStore.PassesThroughLink(Paths.ScratchpadDir(threadKey), destPath))
                return BadRequest(new { error = "That file name is not allowed." });
            await System.IO.File.WriteAllTextAsync(destPath, content);
            BrainFeed.QueueUploads(threadKey, [destPath]);
            return Ok(new { name = fileName, isImage = false, mimeType = mime, promoted = true });
        }

        // So Ari can hand them to the image tools.
        if (isImage)
        {
            string scratchDir = Paths.ScratchpadDir(threadKey);
            Directory.CreateDirectory(scratchDir);
            byte[] imgBytes = Convert.FromBase64String(content);
            if (ProjectStore.PassesThroughLink(scratchDir, Path.Combine(scratchDir, fileName)))
                return BadRequest(new { error = "That file name is not allowed." });
            await System.IO.File.WriteAllBytesAsync(Path.Combine(scratchDir, fileName), imgBytes);
        }

        Attachment attachment = new Attachment { Id = Guid.NewGuid().ToString("N"), Name = fileName, Content = content, IsImage = isImage, MimeType = mime };
        List<Attachment> msgList = pendingMessageAttachments.GetOrAdd(threadKey, _ => new());
        msgList.RemoveAll(a => a.Name == attachment.Name);
        msgList.Add(attachment);
        return Ok(new { id = attachment.Id, name = fileName, isImage, mimeType = mime, content, promoted = false });
    }

    [HttpDelete("{id}/messageAttachments/{attachmentId}")]
    public IActionResult RemoveMessageAttachment([FromRoute(Name = "id")] string threadKey, [FromRoute(Name = "attachmentId")] string id)
    {
        if (pendingMessageAttachments.TryGetValue(threadKey, out List<Attachment>? list))
            list.RemoveAll(a => a.Id == id);
        return Ok();
    }

    [HttpGet("{id}/messageAttachments")]
    public IActionResult GetMessageAttachments([FromRoute(Name = "id")] string threadKey)
    {
        List<Attachment> staged = pendingMessageAttachments.TryGetValue(threadKey, out List<Attachment>? list) ? list : new();
        return Ok(staged.Select(a => new { a.Id, a.Name, a.IsImage, a.MimeType, a.Content }));
    }

    [HttpGet("{id}/messageAttachments/{attachmentId}")]
    public IActionResult GetMessageAttachmentContent([FromRoute(Name = "id")] string threadKey, [FromRoute(Name = "attachmentId")] string id)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        List<ThreadItem> items = FindThread(threadKey)?.History ?? new();
        Attachment? att = items.OfType<Prompt>()
            .SelectMany(i => i.Attachments ?? Enumerable.Empty<Attachment>())
            .FirstOrDefault(a => a.Id == id);
        if (att is null)
            return NotFound();

        if (att.IsImage)
        {
            byte[] bytes = Convert.FromBase64String(att.Content);
            return File(bytes, att.MimeType ?? "image/jpeg");
        }
        return Content(att.Content, "text/plain");
    }

    [HttpGet("{id}/files/content")]
    public IActionResult GetFileContent([FromRoute(Name = "id")] string threadKey, [FromQuery] string path)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest("path is required.");

        string scratchpad = Paths.ScratchpadDir(threadKey);
        // Pictures Ari makes or shows live in the scratchpad even when the chat is bound to a project folder.
        string[] roots = FindThread(threadKey)?.FilesystemRoot is { } bound && bound != scratchpad ? [bound, scratchpad] : [scratchpad];
        string? absPath = null;
        foreach (string root in roots)
        {
            string rootAbs   = Path.GetFullPath(root);
            string candidate = Path.GetFullPath(Path.Combine(rootAbs, path));
            // Without the trailing separator "/x/Foo" would also accept "/x/Foo-secret".
            if (!candidate.StartsWith(rootAbs.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || ProjectStore.IsProtectedPath(Path.GetRelativePath(rootAbs, candidate))
                || ProjectStore.PassesThroughLink(rootAbs, candidate))
                return BadRequest("Access denied.");
            if (System.IO.File.Exists(candidate))
            {
                absPath = candidate;
                break;
            }
        }
        return absPath is null ? NotFound() : ServeFile(absPath);
    }

    // Only the scratchpad, so a project file with the same name can never be shown in a picture's place.
    [HttpGet("{id}/scratchpad/{file}")]
    public IActionResult GetScratchpadFile([FromRoute(Name = "id")] string threadKey, [FromRoute] string file)
    {
        if (Path.GetFileName(file) != file || ProjectStore.IsProtectedPath(file))
            return BadRequest("Access denied.");
        string scratchpad = Path.GetFullPath(Paths.ScratchpadDir(threadKey));
        string absPath    = Path.Combine(scratchpad, file);
        if (ProjectStore.PassesThroughLink(scratchpad, absPath))
            return BadRequest("Access denied.");
        return System.IO.File.Exists(absPath) ? ServeFile(absPath) : NotFound();
    }

    // Saves from before ProjectName was recorded are matched by their folder instead.
    private Project? ProjectOfSaved(string? projectName, string? root) =>
        projectStore.GetAll().FirstOrDefault(p => projectName is not null ? p.Name == projectName : root is not null && p.RootPath == root);

    private IActionResult ServeFile(string absPath)
    {
        string ext = Path.GetExtension(absPath).TrimStart('.').ToLowerInvariant();
        string? shownAs = ext switch { "png" => "image/png", "jpg" or "jpeg" => "image/jpeg", "gif" => "image/gif", "webp" => "image/webp", "mp4" => "video/mp4", "webm" => "video/webm", _ => null };
        return shownAs is not null
            ? PhysicalFile(absPath, shownAs)
            : PhysicalFile(absPath, "application/octet-stream", Path.GetFileName(absPath));
    }

    // Sent while the user is typing, so Engram doesn't sweep mid-composition.
    [HttpPost("{id}/systemContext")]
    public IActionResult SetSystemContext([FromRoute(Name = "id")] string threadKey, [FromBody] InjectContextRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || req.Content is null)
            return BadRequest("Name and Content are required.");
        pendingSystemContext[threadKey] = req.Content;
        return Ok();
    }

    // Background work still running in this chat (images, subagents, other async tools).
    [HttpGet("{id}/tasks")]
    public IActionResult RunningTasks([FromRoute(Name = "id")] string threadKey)
    {
        if (FindThread(threadKey) is not { } thread)
            return Ok(new { tasks = Array.Empty<object>() });
        if (!CanAccessThread(thread))
            return Forbid();
        return Ok(new { tasks = Llm!.RunningTasks(threadKey).Select(t => new { kind = t.Kind, label = t.Label, started = t.Started }) });
    }

    // The model reads it on every turn.
    [HttpGet("{id}/context")]
    public IActionResult GetApiContext([FromRoute(Name = "id")] string threadKey) =>
        FindThread(threadKey) is { } thread ? Ok(new { context = thread.ApiContext }) : NotFound(new { error = "No such thread." });

    [HttpPut("{id}/context")]
    public IActionResult SetApiContext([FromRoute(Name = "id")] string threadKey, [FromBody] ApiContextRequest req)
    {
        if (FindThread(threadKey) is not { } thread)
            return NotFound(new { error = "No such thread." });
        if (req?.Context is { Length: > MAX_API_CONTEXT_CHARS })
            return BadRequest(new { error = $"context is too long ({MAX_API_CONTEXT_CHARS} characters at most)." });
        thread.ApiContext = string.IsNullOrWhiteSpace(req?.Context) ? null : req.Context.Trim();
        return Ok(new { context = thread.ApiContext });
    }

    [HttpDelete("{id}/context")]
    public IActionResult ClearApiContext([FromRoute(Name = "id")] string threadKey)
    {
        if (FindThread(threadKey) is not { } thread)
            return NotFound(new { error = "No such thread." });
        thread.ApiContext = null;
        return Ok(new { context = (string?)null });
    }

    // The app says so while someone is really looking at the chat, so no other device is told about a reply they have read.
    [HttpPost("{id}/seen")]
    public IActionResult Seen([FromRoute(Name = "id")] string threadKey)
    {
        Llm?.Seen(threadKey);
        return Ok();
    }

    [HttpPost("{id}/typing")]
    public IActionResult NotifyTyping([FromRoute(Name = "id")] string threadKey)
    {
        Llm?.NotifyTyping(threadKey);
        return Ok();
    }

    // The partial work is kept, so the next message carries on from it.
    [HttpPost("{id}/interrupt")]
    public IActionResult InterruptProcessing([FromRoute(Name = "id")] string threadKey)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        Llm.Interrupt(threadKey);
        return Ok();
    }

    [HttpPost("{id}/edits/revert")]
    public IActionResult RevertEdits([FromRoute(Name = "id")] string threadKey, [FromQuery] int replies = 1)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        string? summary = Llm.RevertEdits(threadKey, replies);
        return summary is null ? NotFound() : Ok(new { summary });
    }

    // The turn keeps running and folds the message into her current chain of thought.
    [HttpPost("{id}/interjections")]
    public IActionResult Interject([FromRoute(Name = "id")] string threadKey, [FromBody] InterjectRequest body)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        pendingMessageAttachments.TryGetValue(threadKey, out List<Attachment>? staged);
        bool folded = Llm.Interject(threadKey, GetUsername(), body?.Text ?? "", staged?.ToList() ?? new(), body?.ClientId);
        if (folded)
            pendingMessageAttachments.TryRemove(threadKey, out _);
        return folded ? Ok() : Conflict("Thread is not streaming.");
    }

    // Earlier replies keep the persona they were written in.
    [HttpPut("{id}/persona")]
    public IActionResult ChoosePersona([FromRoute(Name = "id")] string threadKey, [FromBody] PersonaChoice body)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        if (!PersonaStore.Exists(body?.PersonaId))
            return NotFound(new { error = "No such persona." });
        return Llm.SetThreadPersona(threadKey, body!.PersonaId!) ? Ok() : NotFound();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> CloseThread([FromRoute(Name = "id")] string threadKey)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ARI is not ready yet.");
        // Closing a thread that only Persistent Threads still holds deletes it for good.
        if (!Llm.Threads.ContainsKey(threadKey) && Llm.DeletePersisted(threadKey))
            return Ok();
        bool closed = await Llm.CloseThreadAsync(threadKey);
        return closed ? Ok() : NotFound();
    }

    private static readonly ConcurrentDictionary<string, DateTime> recentSends = new();
    private const int REPEAT_SEND_MINUTES = 10;

    private static bool IsRepeatSend(string threadKey, string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            return false;
        DateTime now = DateTime.UtcNow;
        foreach (KeyValuePair<string, DateTime> old in recentSends)
            if (now - old.Value > TimeSpan.FromMinutes(REPEAT_SEND_MINUTES))
                recentSends.TryRemove(old.Key, out _);
        bool repeat = !recentSends.TryAdd($"{threadKey}|{clientId}", now);
        if (repeat)
            Shared.Logger.LogInformation("[Threads] [{ThreadKey}] dropped a repeated send ({ClientId}).", threadKey, clientId);
        return repeat;
    }

    [HttpPost("{id}/messages")]
    public async Task Stream([FromRoute(Name = "id")] string threadKey, [FromBody] StreamRequest body, CancellationToken cancellationToken)
    {
        body ??= new StreamRequest("");
        string prompt = body.Prompt ?? string.Empty;
        // Sending to an expired thread reopens it with its history, context and owner.
        // Bound again to its project, so the sidebar keeps filing it there.
        if (Llm?.ReopenPersisted(threadKey) is { } reopened && ProjectOfSaved(reopened.ProjectName, reopened.FilesystemRoot) is { } reopenedProject)
            projectStore.BindThread(reopened.Key, reopenedProject.Id);
        // The thread flag is enforced as an edit block in the Coder's tools; the prompt only steers.
        Llm?.SetSafeMode(threadKey, body?.SafeMode == true);
        if (body?.SafeMode == true)
            prompt = string.IsNullOrWhiteSpace(prompt)
                ? SafeModePromptStore.Get()
                : $"{prompt}\n\n{SafeModePromptStore.Get()}";
        Response.Headers[HeaderNames.ContentType] = "text/event-stream";
        Response.Headers[HeaderNames.CacheControl] = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        bool v2 = Request.Query["format"] == "v2";
        JsonSerializerOptions mvcJson = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<JsonOptions>>(HttpContext.RequestServices).Value.JsonSerializerOptions;
        StreamEvents events = new(mvcJson);
        async Task Control(string kind, string? message = null, CancellationToken ct = default)
        {
            string line = v2
                ? (kind == "error" ? events.Format("error", new { message }) : events.Format("message.done", new { message = (object?)null }))
                : (kind == "error" ? $"data: [ERROR] {message}\n\n" : "data: [DONE]\n\n");
            await Response.WriteAsync(line, ct);
        }

        // A phone that loses signal mid-send can replay the same POST; the repeat must not become a second message.
        if (IsRepeatSend(threadKey, body.ClientId))
        {
            await Control("done", null, cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
            return;
        }

        if (Llm is null)
        {
            await Control("error", "ARI is not ready yet.", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
            return;
        }

        // Queued rather than rejected while the model servers boot (#77).
        if (!Llm.Servers.Any(s => s.Status == ServerStatus.Online)
            && !Llm.Servers.Any(s => s.BootStartup || s.Status == ServerStatus.Starting))
        {
            await Control("error", "No model server is running. Open the control panel, choose the model you want, and start a server.", cancellationToken);
            await Control("done", null, cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
            return;
        }

        if (Llm.Servers.Any(s => s.BootStartup && s.Status != ServerStatus.Online))
        {
            DateTime bootDeadline = DateTime.UtcNow.AddMinutes(BOOT_WAIT_MINUTES);
            while (DateTime.UtcNow < bootDeadline
                   && Llm.Servers.Any(s => s.BootStartup && s.Status != ServerStatus.Online))
                await Task.Delay(BOOT_POLL_MS, cancellationToken);
            if (Llm.Servers.Any(s => s.BootStartup && s.Status != ServerStatus.Online))
            {
                await Control("error", "ARI's model server has not come online — please try again in a moment.", cancellationToken);
                await Control("done", null, cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
                return;
            }
        }

        // At about 4 characters a token, against the thread's configured budget.
        (int _, int contextLimit) = Llm.GetContextStats(threadKey);
        int effectiveLimit = contextLimit > 0 ? contextLimit : FALLBACK_CONTEXT_TOKENS;
        int estimatedTokens = prompt.Length / CHARS_PER_TOKEN;
        if (estimatedTokens > effectiveLimit)
        {
            await Response.WriteAsync("data: Your message is too large for me to process. Please attach the content as a file instead.\n\n", cancellationToken);
            await Control("done", null, cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
            return;
        }

        pendingMessageAttachments.TryRemove(threadKey, out List<Attachment>? msgAtts);
        pendingFileNotes.TryRemove(threadKey, out List<string>? fileNotes);
        pendingSystemContext.TryRemove(threadKey, out string? systemContextBlock);

        // An empty prompt vanishes from history, so a turn started now would answer the previous message instead.
        if (string.IsNullOrWhiteSpace(body?.Prompt) && (msgAtts is null || msgAtts.Count == 0) && (fileNotes is null || fileNotes.Count == 0))
        {
            await Control("done", null, cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
            return;
        }
    /// ##########################


        /// ##########################
        ///     Scratchpad wiring
        /// ##########################
        string? platformContext = null;
        {
            string scratchpadDir = Paths.ScratchpadDir(threadKey);
            LLM.Thread? scratchThread = FindThread(threadKey);
            bool hasScratchpad = Directory.Exists(scratchpadDir) && Directory.GetFiles(scratchpadDir, "*", SearchOption.AllDirectories).Length > 0;
            bool noProjectBound = !ThreadProjects.ContainsKey(threadKey);

            if (hasScratchpad && noProjectBound && scratchThread is not null && scratchThread.FilesystemRoot is null)
            {
                scratchThread.FilesystemRoot = scratchpadDir;
                scratchThread.IsBrainVault = false;
                scratchThread.Ct = CancellationToken.None;

                string[] files = Directory.GetFiles(scratchpadDir, "*", SearchOption.AllDirectories);
                StringBuilder listing = new StringBuilder();
                listing.AppendLine("[Workspace files]");
                foreach (string f in files)
                    listing.AppendLine(Path.GetRelativePath(scratchpadDir, f));
                listing.AppendLine("Use list_directory and read_file to inspect these files. PDF, Word, PowerPoint and Excel files are read with read_document (never the shell).");
                platformContext = listing.ToString().TrimEnd();
            }
        }

        if (ThreadProjects.TryGetValue(threadKey, out string? pid))
        {
            Project? project = projectStore.Get(pid);
            if (project is not null)
            {
                StringBuilder ctx = new StringBuilder();
                ctx.AppendLine($"Project: {project.Name}");
                if (!string.IsNullOrWhiteSpace(project.Instructions))
                    ctx.AppendLine().AppendLine(project.Instructions);

                // In the system prompt, a stable cached prefix, and never shown as part of the conversation.
                if (systemContextBlock is not null)
                {
                    ctx.AppendLine().AppendLine(systemContextBlock);
                    ctx.AppendLine("Use list_directory to explore subdirectories and read_file to read files.");
                }
                // Without a tree from the desktop app, it is built here so every project thread starts knowing what's in the folder.
                else if (project.RootPath is { } overviewRoot && Directory.Exists(overviewRoot))
                    ctx.AppendLine().AppendLine(ProjectOverview.Build(overviewRoot));

                // Path.Exists, not Directory.Exists: a submodule's .git is a file.
                if (project.RootPath is { } root && Directory.Exists(root))
                {
                    bool hasRepos = Path.Exists(Path.Combine(root, ".git"))
                        || Directory.EnumerateDirectories(root).Any(d => Path.Exists(Path.Combine(d, ".git")));
                    if (hasRepos)
                        ctx.AppendLine()
                           .AppendLine("This project contains git repositories. Load git_tools to get the `git` tool, which lists the available repos automatically. Before working in any repo, run git({repo}, \"fetch\") then git({repo}, \"status\") to check for upstream changes, and git({repo}, \"pull\") to update. Always work on up-to-date code.");
                }

                ctx.AppendLine().AppendLine(ProjectKnowledge.ContextFor(project.Id, project.Name, User.IsAdmin()));
                platformContext = ctx.ToString().TrimEnd();

                LLM.Thread? boundThread = FindThread(threadKey);

                if (boundThread is null && (project.ChatPipeline ?? "auto").Equals("auto", StringComparison.OrdinalIgnoreCase)
                    && ProjectCodeRules.RunsAsCode(project))
                    Llm.ForceCodeThread(threadKey);

                // So Engram can file a code thread's decisions on the right project.
                if (boundThread is not null)
                {
                    boundThread.ProjectName = project.Name;
                    boundThread.ProjectId   = project.Id;
                }

                // Every message, so the file tools resolve correctly; the desktop's local path wins when given.
                if (boundThread is not null && project is { RootPath: { } serverRoot })
                {
                    boundThread.FilesystemRoot   = serverRoot;
                    boundThread.IsBrainVault  = false;
                    boundThread.Ct            = CancellationToken.None;
                    if (boundThread.PlatformContext is null)
                        Llm.RefreshProjectMap(threadKey);
                }

            }
        }

        if (fileNotes is { Count: > 0 })
        {
            string noteLines = fileNotes.Count == 1
                ? $"[{fileNotes[0]} was uploaded to your workspace — use read_file to inspect it.]"
                : "[The following files were uploaded to your workspace — use read_file to inspect them: "
                  + string.Join(", ", fileNotes) + "]";
            // A document's text comes with the message that brought it, so Ari can answer about it straight away
            // instead of only seeing its name. Long ones are cut, and read_document still has the rest.
            string workspace = UploadDir(threadKey);
            foreach (string name in fileNotes)
            {
                string? text = null;
                try { text = BrainFeed.DocumentText(Path.Combine(workspace, name)); }
                catch (Exception ex) { Shared.Logger.LogInformation("[Threads] couldn't read {File} for Ari: {Error}", name, ex.Message); }
                if (!string.IsNullOrWhiteSpace(text))
                    noteLines += $"\n[The text of {name}, as sent (use read_document for anything cut off):]\n{text.Trim()}\n[End of {name}]";
            }
            platformContext = string.IsNullOrEmpty(platformContext)
                ? noteLines
                : platformContext + "\n" + noteLines;
        }

        // No deltas arrive while the model processes a large context, so a heartbeat keeps the connection alive.
        using SemaphoreSlim writeLock = new(1, 1);
        using CancellationTokenSource heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        async Task WriteEventAsync(string payload)
        {
            // None, so a client disconnect doesn't throw.
            await writeLock.WaitAsync(CancellationToken.None);
            try
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                await Response.WriteAsync(payload, CancellationToken.None);
                await Response.Body.FlushAsync(CancellationToken.None);
            }
            catch { /* swallow broken pipe — client navigated away */ }
            finally { writeLock.Release(); }
        }

        Task heartbeat = Task.Run(async () =>
        {
            try
            {
                while (!heartbeatCts.Token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(HEARTBEAT_SECONDS), heartbeatCts.Token);
                    await WriteEventAsync(": keepalive\n\n");
                }
            }
            catch (OperationCanceledException) { /* normal shutdown */ }
            catch { /* a broken pipe here is harmless — the main path reports the error */ }
        });

        try
        {
            string username = GetUsername();
            // None, so a client disconnect never cancels the reply; /interrupt still does.
            string? effectiveLocalPath = string.IsNullOrWhiteSpace(body.LocalPath) || !User.IsAdmin() ? null : body.LocalPath;
            if (effectiveLocalPath is null
                && ThreadProjects.TryGetValue(threadKey, out string? boundProjectId)
                && projectStore.Get(boundProjectId) is { RootPath: { } rootPath })
                effectiveLocalPath = rootPath;

            // Every message, from the caller's own login, so the flag can't outlive a role change.
            LLM.Thread chatThread = GetOrCreateThread(threadKey);
            chatThread.IsAdminChat = User.IsAdmin();
            // Owner-only pinned tools are kept for the owner and taken back from a guest.
            ToolFactories.SyncPinned(chatThread);

            if (v2)
                await WriteEventAsync(events.Format("message.start", new { threadId = threadKey }));
            await Llm.PromptStreaming(threadKey, prompt, username, platformContext, async accumulated =>
            {
                if (v2)
                {
                    foreach (string evt in events.FromAccumulated(accumulated))
                        await WriteEventAsync(evt);
                    return;
                }
                string escaped = accumulated.Replace("\n", "\\n").Replace("\r", "");
                await WriteEventAsync($"data: {escaped}\n\n");
            }, CancellationToken.None, messageAttachments: msgAtts,
               localPath: effectiveLocalPath);
            if (v2)
            {
                Response? finished = chatThread.History.OfType<Response>().LastOrDefault();
                await WriteEventAsync(events.Format("message.done", new { message = finished is null ? null : JsonSerializer.SerializeToNode<ThreadItem>(finished, mvcJson) }));
            }
            else
                await WriteEventAsync("data: [DONE]\n\n");
        }
        catch (OperationCanceledException)
        {
            await WriteEventAsync(v2 ? events.Format("message.cancelled", new { }) : "data: [CANCELLED]\n\n");
        }
        catch (Exception ex)
        {
            // Admins get the reason; everyone else only that it failed.
            Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ILoggerFactory>(HttpContext.RequestServices).CreateLogger("ARI.Threads").LogError(ex, "Reply failed on thread {Thread}", threadKey);
            string failure = User.IsAdmin() ? ex.Message : "Something went wrong while replying.";
            await WriteEventAsync(v2 ? events.Format("error", new { message = failure }) : $"data: [ERROR] {failure}\n\n");
        }
        finally
        {
            heartbeatCts.Cancel();
            try { await heartbeat; } catch { /* ignore */ }
        }
        /// ##########################
    }
}

public record StreamRequest(string Prompt, string? LocalPath = null, bool SafeMode = false, string? ClientId = null);
public record InterjectRequest(string? Text, string? ClientId = null);
public record PersonaChoice(string? PersonaId);
public record ApprovalAnswer(bool Allow, string? Decision = null);
public record PromoteToProjectRequest(string Name, string? Category = null);
public record CommandRequest(string? ThreadKey, string Input);
public record SetThreadProjectRequest(string? ProjectId);
public record NewThreadRequest(string? ProjectId, bool Desktop = false, string? Pipeline = null, string? Context = null);
public record ApiContextRequest(string? Context);
public record InjectContextRequest(string Name, string Content);
public record ThreadEntry(string Key, string? AgentName, bool IsInternal, DateTime LastMessageAt, int MessageCount, string State = "active", bool IsCodeMode = false, string? ProjectName = null, string? ProjectId = null, string Pipeline = "dialogue", string? Title = null, string? OwnerName = null, string? ParentKey = null, string? Label = null, string Status = "idle", string? PersonaId = null, bool DesktopBound = false, bool DesktopConnected = false);
