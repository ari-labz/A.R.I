using ARI.API.Auth;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ARI.Common;
using ARI.LLM;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace ARI.API;

public static class ClientWebSocket
{
    // Carries the owning socket so a closed connection can fail its own calls at once instead of leaving them to time out.
    private static readonly ConcurrentDictionary<string, (WebSocket Ws, TaskCompletionSource<string> Tcs)> pendingFileCalls = new();
    private static readonly ConcurrentDictionary<string, string> pendingCallLabels = new();

    // Survives reconnections until the thread is deleted.
    private static readonly ConcurrentDictionary<string, FileToolState> threadFileState = new();

    // A stale connection's cleanup must not strip tools a newer connection has registered.
    private static readonly ConcurrentDictionary<string, Guid> threadToolOwner = new();

    private sealed class FileToolState
    {
        // Each spawned Coder gets a fresh child scope, since its context starts empty, linked to the architect's.
        public FileToolState? Parent { get; init; }

        // Must be re-read before further edits.
        public ConcurrentDictionary<string, byte> DirtyFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        // Reset on read_file.
        public ConcurrentDictionary<string, int> EditFailures { get; } = new(StringComparer.OrdinalIgnoreCase);
        // Re-reading a range already in context re-injects uncached tokens, so a repeat within the same turn is short-circuited.
        public ConcurrentDictionary<string, List<(int Start, int End, int Turn)>> ReadRanges { get; } = new(StringComparer.OrdinalIgnoreCase);
        // preview_file must come first so the model sees the length and outline, then picks a range.
        public ConcurrentDictionary<string, byte> PreviewedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        // Captured before this scope's first edit of the file: the restore point revert_file writes back.
        public ConcurrentDictionary<string, string> Snapshots { get; } = new(StringComparer.OrdinalIgnoreCase);
        // So small files are served directly without the preview round trip.
        public ConcurrentDictionary<string, int> KnownLineCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        // write_file may rewrite only these; an existing file is changed with edit_file.
        public ConcurrentDictionary<string, byte> CreatedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public FileToolState Root
        {
            get
            {
                FileToolState s = this;
                while (s.Parent is not null)
                    s = s.Parent;
                return s;
            }
        }

        // Linked scopes' line numbers are stale too, so they forget the file as well.
        public void InvalidateFile(string path)
        {
            for (FileToolState? s = this; s is not null; s = s.Parent)
            {
                s.ReadRanges.TryRemove(path, out _);
                s.PreviewedFiles.TryRemove(path, out _);
                s.KnownLineCounts.TryRemove(path, out _);
            }
        }
    }

    public static async Task HandleAsync(WebSocket ws, HttpContext ctx, LLMModule llm, ILogger log)
    {
        string threadKey = ctx.Request.Query.TryGetValue("threadKey", out StringValues tkv) && !string.IsNullOrWhiteSpace(tkv)
            ? tkv.ToString()
            : $"client-{Guid.NewGuid():N}";

        log.LogInformation("[Client] Incoming WebSocket  threadKey={Key}", threadKey);

        List<string> fileTree = new List<string>();
        ConnectionState state    = new ConnectionState();
        Guid connId  = Guid.NewGuid();

        FileToolState fileState = threadFileState.GetOrAdd(threadKey, _ => new FileToolState());

        LLM.Thread codeThread;
        try
        {
            codeThread = llm.GetOrCreateCodeThread(threadKey);
            codeThread.OwnerId ??= ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            log.LogInformation("[Client] Code thread ready: {Key}", threadKey);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "[Client] Failed to get code thread");
            await ws.CloseAsync(WebSocketCloseStatus.InternalServerError, ex.Message, CancellationToken.None);
            return;
        }

        RegisterTools(codeThread, ws, log, fileState, connId);
        // The sidebar shows the desktop-connected icon.
        codeThread.RaiseUpdated();

        try
        {
            log.LogInformation("[Client] Entering receive loop");
            await ReceiveLoop(ws, llm, codeThread, threadKey, fileTree, state, fileState, log, connId, ctx.User, ctx.RequestServices);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException)
        {
            // A client leaving without the close handshake (closed tab, sleep, dropped network) is normal, not a crash.
            log.LogInformation("[Client] Connection ended without a clean close: {Reason}", ex.Message);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "[Client] Receive loop crashed");
        }
        finally
        {
            UnregisterIfOwner(codeThread, connId, log);
            FailPendingCallsFor(ws, log);
            log.LogInformation("[Client] Session ended ({Thread})", threadKey);
        }
    }

    private static readonly string[] clientToolNames =
        { "preview_file", "read_file", "list_directory", "search_files", "find_files", "edit_file", "write_file",
          "delete_file", "move_file", "run_command", "revert_file" };

    // A connection that was reconnected over must not strip the newer connection's tools.
    private static void UnregisterIfOwner(LLM.Thread thread, Guid connId, ILogger log)
    {
        if (!threadToolOwner.TryGetValue(thread.Key, out Guid owner) || owner != connId)
        {
            log.LogInformation("[Client] Skipping tool unregister on {Thread} — a newer connection owns the tools.", thread.Key);
            return;
        }
        threadToolOwner.TryRemove(thread.Key, out _);
        thread.ClientToolCloner = null;
        foreach (string tool in clientToolNames)
            thread.UnregisterTool(tool);
        thread.DesktopConnected = false;
        thread.Desktop = null;
        // The sidebar's desktop-connected icon goes out.
        thread.RaiseUpdated();
    }

    // Instead of leaving them to expire on Forward's timeout.
    private static void FailPendingCallsFor(WebSocket ws, ILogger log)
    {
        foreach ((string callId, (WebSocket Ws, TaskCompletionSource<string> Tcs) pending) in pendingFileCalls)
        {
            if (!ReferenceEquals(pending.Ws, ws))
                continue;
            // Another thread already resolved it.
            if (!pendingFileCalls.TryRemove(callId, out _))
                continue;
            pendingCallLabels.TryRemove(callId, out string? label);
            log.LogWarning("[Client] connection closed with call in flight — failing immediately  {Label}  callId={CallId}", label, callId);
            pending.Tcs.TrySetResult(
                "[Error: the desktop client is disconnected, so this call could not complete. The client " +
                "usually reconnects within a few seconds — retry the call once, and if it still fails, " +
                "stop and tell the user the client connection was lost.]");
        }
    }

    private static readonly string[] unityTools = ["unity", "unity_install_bridge"];

    // Left to find them, she went through the server's own files for the bridge instead.
    private static void GiveUnityTools(LLM.Thread thread, List<string> fileTree)
    {
        if (!fileTree.Any(f => f.Replace('\\', '/').EndsWith("ProjectSettings/ProjectVersion.txt", StringComparison.Ordinal)))
            return;
        foreach (string name in unityTools)
            if (!thread.tools.ContainsKey(name) && PluginTools.Find(name) is { } found && PluginTools.IsAvailable(found.Plugin) && ToolRegistry.IsEnabled(name) && ToolFactories.TryBuild(name, thread, out Tool tool))
                tool.Register(thread);
    }

    // For tools that work with a program on the user's computer, such as the Unity editor.
    private static void LinkDesktop(LLM.Thread thread, WebSocket ws, ILogger log)
    {
        thread.DesktopBound = thread.DesktopConnected = true;
        thread.Desktop = new DesktopLink(
            (port, path)    => Forward(ws, log, "local_request", JsonSerializer.Serialize(new { port = port.ToString(), path }), "path"),
            (path, content) => Forward(ws, log, "write_file", JsonSerializer.Serialize(new { path, content }), "path"),
            path            => new ClientFileSystem(ws, log).ReadBytes(path),
            command         => Forward(ws, log, "run_command", JsonSerializer.Serialize(new { command }), "command"));
    }

    private static void RegisterTools(LLM.Thread thread, WebSocket ws, ILogger log, FileToolState fileState, Guid connId)
    {
        threadToolOwner[thread.Key] = connId;
        LinkDesktop(thread, ws, log);

        // Without their own ledgers, a Coder's reads would count against the architect's.
        thread.ClientToolCloner = child =>
        {
            LinkDesktop(child, ws, log);
            RegisterCoderScopeTools(child, ws, log, new FileToolState { Parent = fileState }, thread);
            return true;
        };

        RegisterAgentTools(thread, ws, log, fileState, epochThread: thread, coderScope: false);
    }

    // The same tools as the parent, run_command included, so commands run on the user's machine and not the server.
    private static void RegisterCoderScopeTools(LLM.Thread child, WebSocket ws, ILogger log, FileToolState childState, LLM.Thread epochThread)
        => RegisterAgentTools(child, ws, log, childState, epochThread, coderScope: true);

    private static void RegisterAgentTools(LLM.Thread thread, WebSocket ws, ILogger log, FileToolState fileState, LLM.Thread epochThread, bool coderScope)
    {
        RegisterTool(thread, ws, log,
            name: "run_command",
            description: "Run a shell command in the project's root directory and get back its stdout, stderr and exit code. Use this to build, test, or inspect the project after making changes — e.g. 'dotnet build', 'dotnet test', 'git status'. Commands not on the user's allow list require their approval before running, so prefer concrete, non-destructive commands and do not chain commands with ; && or |.",
            parameters: new { type = "object", properties = new { command = new { type = "string", description = "The exact command line to run, e.g. 'dotnet build'." } }, required = new[] { "command" } },
            displayVerb: "Running", displayDoneVerb: "Ran",
            labelField: "command",
            customDisplay:     argsJson => RunCommandMarker(argsJson, "start"),
            customDisplayDone: argsJson => RunCommandMarker(argsJson, "end"),
            preCheck: argsJson => CheckRunCommand(argsJson));

        RegisterTool(thread, ws, log,
            name: "preview_file",
            description: "Get a class-diagram outline of a file — its types with base/interfaces, and every field, property and method SIGNATURE with types and line numbers. This answers \"how do I USE this?\" and for most files it is ALL you need: to bind to a data class, call a method, or place a control, the outline gives you the exact names — no read required. Prefer this over read_file by default; only read_file (a narrow range) when you must see how a specific method behaves inside because you are copying it.",
            parameters: new { type = "object", properties = new { path = new { type = "string", description = "File path relative to project root, or an absolute path anywhere on the user's machine." } }, required = new[] { "path" } },
            displayVerb: "Previewing", displayDoneVerb: "Previewed",
            labelField: "path",
            // No end marker: Agent.cs holds this card in the present tense until the next batch or the real reply.
            customDisplayDone: _ => "",
            // The client returns raw content and the outline is built here, so there is one extractor (#138).
            postHook: (argsJson, result) =>
            {
                string built = BuildClientPreview(ExtractToolPath(argsJson), result);
                MarkPreviewed(argsJson, built, fileState);
                return built;
            });

        RegisterTool(thread, ws, log,
            name: "read_file",
            description: "Read a SPECIFIC RANGE of a file — use this sparingly. Most of the time preview_file is enough: it gives the exact members to USE a type, so you do NOT need to read it. Only read when you must see how a specific method BEHAVES inside because you are copying/imitating it — and then read just THAT method's lines (preview gave you its line number), not the whole file. Lines come back numbered so you can edit_file by line number afterwards. HARD LIMIT: at most 100 lines per call — wider requests are rejected without being read. ALWAYS preview_file first, then pass start_line and end_line for the exact range. Reading a whole file, or reading 'to be sure', bloats your context and is the main reason this pipeline runs out of room. You never need to re-read a file you already have (edit_file returns the updated lines around your change).",
            parameters: new { type = "object", properties = new {
                path       = new { type = "string",  description = "File path relative to project root, or an absolute path anywhere on the user's machine" },
                start_line = new { type = "integer", description = "First line to read (1-based, inclusive). Omit to read from the start." },
                end_line   = new { type = "integer", description = "Last line to read (1-based, inclusive). Omit to read to the end." }
            }, required = new[] { "path" } },
            displayVerb: "Reading", displayDoneVerb: "Read",
            labelField: "path",
            // The label carries the line range so consecutive window reads of one file look distinct.
            customDisplay: argsJson => ReadCardMarker(argsJson, "start"),
            // No end marker, for the same reason as preview_file.
            customDisplayDone: _ => "",
            preCheck: argsJson => CheckRedundantRead(argsJson, fileState, epochThread)
                                  ?? CheckReadWindow(argsJson, fileState),
            postHook: (argsJson, result) => ReadPostHook(argsJson, result, fileState, epochThread),
            divert:   argsJson => PreviewBeforeRead(argsJson, ws, log, fileState));

        RegisterTool(thread, ws, log,
            name: "list_directory",
            description: "List files and subdirectories at a path within the project.",
            parameters: new { type = "object", properties = new { path = new { type = "string", description = "Directory path relative to project root, or an absolute path anywhere on the user's machine. Defaults to root." } }, required = Array.Empty<string>() },
            displayVerb: "Listing directory", displayDoneVerb: "Listed directory",
            labelField: "path");

        // A task often names a symbol that lives in another file, which the Coder must locate.
        RegisterTool(thread, ws, log,
            name: "search_files",
            description: "Search file contents with a regular expression. Returns each match as 'path:line: text' — the line numbers let you edit_file directly WITHOUT reading the whole file. Case-sensitive by default; set ignore_case for a case-insensitive search. Use this to find every call site / definition before changing a symbol.",
            parameters: new { type = "object", properties = new { pattern = new { type = "string", description = "Regular expression to search for, e.g. 'GrantAccess\\(' or 'class\\s+Token'." }, path = new { type = "string", description = "Directory to search in, relative to project root, or an absolute path anywhere on the user's machine." }, glob = new { type = "string", description = "File filter e.g. '*.cs'. Defaults to all files." }, ignore_case = new { type = "boolean", description = "Set true for a case-insensitive match. Defaults to false." } }, required = new[] { "pattern" } },
            displayVerb: "Searching", displayDoneVerb: "Searched",
            labelField: "pattern");

        RegisterTool(thread, ws, log,
            name: "edit_file",
            description: "Edit a file by replacing one or more line ranges with new text. REQUIREMENT: read_file the file first — you edit BY LINE NUMBER using the 1-based line numbers shown by read_file/search_files. Set start_line and end_line (inclusive) and new_string (the replacement text only; an empty string deletes the range). You never retype existing code — you point at the lines you can already see. To change several places at once, pass an 'edits' array of {start_line, end_line, new_string}; they all resolve against the file as you last read it, so line numbers don't shift between them. Batch every change to one file into a single call's 'edits' array — that way you don't have to re-read between edits. After a successful edit you get back the updated, re-numbered lines around your change; read those instead of re-reading the file to verify it landed. Use write_file for a new file or a full rewrite.",
            parameters: new { type = "object", properties = new {
                path       = new { type = "string",  description = "File path relative to project root" },
                start_line = new { type = "integer", description = "First line to replace (1-based, inclusive, exactly as shown by read_file/search_files)." },
                end_line   = new { type = "integer", description = "Last line to replace (1-based, inclusive). Defaults to start_line for a single line." },
                new_string = new { type = "string",  description = "Replacement text for the line range — the replacement code only, without the read_file line-number prefix. Empty string deletes the range." },
                edits      = new { type = "array",   description = "Batch several changes to this file at once; each item is {start_line, end_line, new_string}. They resolve against the file as you last read it and apply together." }
            }, required = new[] { "path" } },
            displayVerb: "Editing", displayDoneVerb: "Edited",
            labelField: "path",
            customDisplay: argsJson =>
            {
                // Read leniently so the filename survives any later failure.
                string label = EditLabel(argsJson);
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(argsJson);
                    (int added, int removed) = EditCounts(doc.RootElement);
                    return $"<!--ari-tool-start:edit_file:{label}|+{added}|-{removed}-->";
                }
                catch { return $"<!--ari-tool-start:edit_file:{label}-->"; }
            },
            customDisplayDone: argsJson =>
            {
                string label = EditLabel(argsJson);
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(argsJson);
                    string newStr  = doc.RootElement.TryGetProperty("new_string", out JsonElement ne) ? ne.GetString() ?? "" : "";
                    (int added, int removed) = EditCounts(doc.RootElement);
                    string patch   = BuildPatch(newStr);
                    string encoded = patch.Length is > 0 and <= 10_000
                        ? Convert.ToBase64String(Encoding.UTF8.GetBytes(patch))
                        : "";
                    return $"<!--ari-tool-end:edit_file:{label}|+{added}|-{removed}|{encoded}-->";
                }
                catch { return $"<!--ari-tool-end:edit_file:{label}|+0|-0-->"; }
            },
            preCheck: argsJson => CheckDirty(argsJson, fileState),
            preForward: argsJson => EnsureSnapshot(argsJson, ws, log, fileState),
            postHook: (argsJson, result) => TrackEditResult(argsJson, result, fileState));

        RegisterTool(thread, ws, log,
            name: "write_file",
            description: "Create a new file, including any missing parent directories. It can't replace an existing file (change those with edit_file), except one you created earlier in this conversation. It can't declare a class, struct, interface, enum or record whose name is already declared in another file.",
            parameters: new { type = "object", properties = new { path = new { type = "string", description = "File path relative to project root" }, content = new { type = "string", description = "Full content to write" } }, required = new[] { "path", "content" } },
            displayVerb: "Writing", displayDoneVerb: "Written",
            labelField: "path",
            customDisplay: argsJson =>
            {
                try
                {
                    using JsonDocument doc  = JsonDocument.Parse(argsJson);
                    string path    = doc.RootElement.TryGetProperty("path",    out JsonElement pe) ? pe.GetString() ?? "" : "";
                    string content = doc.RootElement.TryGetProperty("content", out JsonElement ce) ? ce.GetString() ?? "" : "";
                    string label   = Path.GetFileName(path.Trim('"', '\'', ' ', '\\')).Replace("--", "&#45;&#45;");
                    int added      = content.Split('\n').Length;
                    return $"<!--ari-tool-start:write_file:{label}|+{added}-->";
                }
                catch { return "<!--ari-tool-start:write_file:file-->"; }
            },
            customDisplayDone: argsJson =>
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(argsJson);
                    string path    = doc.RootElement.TryGetProperty("path",    out JsonElement pe) ? pe.GetString() ?? "" : "";
                    string content = doc.RootElement.TryGetProperty("content", out JsonElement ce) ? ce.GetString() ?? "" : "";
                    string label   = Path.GetFileName(path.Trim('"', '\'', ' ', '\\')).Replace("--", "&#45;&#45;");
                    int added      = content.Split('\n').Length;
                    string patch   = string.Join("\n", content.Split('\n').Select(l => "+" + l));
                    string encoded = patch.Length <= 10_000
                        ? Convert.ToBase64String(Encoding.UTF8.GetBytes(patch))
                        : "";
                    return $"<!--ari-tool-end:write_file:{label}|+{added}|{encoded}-->";
                }
                catch { return "<!--ari-tool-end:write_file:file-->"; }
            },
            preCheck: argsJson => CheckDirty(argsJson, fileState),
            divert: argsJson => BlockExistingOrDuplicate(argsJson, ws, log, fileState),
            preForward: argsJson => EnsureSnapshot(argsJson, ws, log, fileState),
            postHook: (argsJson, result) =>
            {
                MarkWriteDirty(argsJson, result, fileState);
                return null;
            });

        // Finding a file's real path by name is the other half of locating a reference.
        RegisterTool(thread, ws, log,
                name: "find_files",
                description: "Find files by name with a glob pattern, e.g. '*.cs', 'Token*.cs', or '**/Security/*.cs'. Returns paths relative to the project root. Use search_files to match file contents.",
                parameters: new { type = "object", properties = new { pattern = new { type = "string", description = "Glob pattern, e.g. '*.cs' or '**/Token*.cs'." }, path = new { type = "string", description = "Directory to search under, relative to project root, or an absolute path anywhere on the user's machine. Defaults to root." } }, required = new[] { "pattern" } },
                displayVerb: "Finding", displayDoneVerb: "Found",
                labelField: "pattern");

        RegisterTool(thread, ws, log,
            name: "delete_file",
            description: "Delete a file from the project. Use only when explicitly required (e.g. removing a file after merging its contents elsewhere). The user is asked to confirm before the deletion happens.",
            parameters: new { type = "object", properties = new { path = new { type = "string", description = "File path relative to project root." } }, required = new[] { "path" } },
            displayVerb: "Deleting", displayDoneVerb: "Deleted",
            labelField: "path");

        RegisterTool(thread, ws, log,
            name: "move_file",
            description: "Move or rename a file within the project. Creates destination directories as needed. Fails if the destination already exists.",
            parameters: new { type = "object", properties = new { source = new { type = "string", description = "Current file path relative to project root." }, destination = new { type = "string", description = "New file path relative to project root." } }, required = new[] { "source", "destination" } },
            displayVerb: "Moving", displayDoneVerb: "Moved",
            labelField: "source");

        // Fully server-side: the snapshot is written back through the client's write_file.
        RegisterTool(thread, ws, log,
            name: "revert_file",
            description: "Restore a file to its pre-edit snapshot (taken automatically before your first edit of it this task). Use when an edit has left the file broken and a single tight follow-up edit cannot fix it: revert, re-read, then redo the edit from scratch.",
            parameters: new { type = "object", properties = new { path = new { type = "string", description = "File path relative to project root." } }, required = new[] { "path" } },
            displayVerb: "Reverting", displayDoneVerb: "Reverted",
            labelField: "path",
            divert: argsJson => RevertFromSnapshot(argsJson, ws, log, fileState));
    }

    /// ##########################
    ///     File-tool guardrail helpers
    /// ##########################
    // Stops run_command being used to read files.
    private static string? CheckRunCommand(string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            string cmd = (doc.RootElement.TryGetProperty("command", out JsonElement ce) ? ce.GetString() ?? "" : "").Trim();
            if (string.IsNullOrWhiteSpace(cmd))
                return null;

            string firstToken = cmd.Split(' ', 2)[0].ToLowerInvariant();
            if (IsFileReader(firstToken, cmd) && !WritesToFile(cmd))
                return $"Use read_file instead of '{firstToken}' to read files. Pass the file path directly to read_file.";

            // Shell commits would skip the commit-attribution setting, which the git tool applies.
            if (shellGitCommit.IsMatch(cmd))
                return "Use the git tool to commit (command: \"commit\"), not run_command. It signs the commit as ARI per the user's attribution setting.";

            // grep with an empty pattern prints the whole file, the usual way round the block above.
            if (firstToken == "grep" && (cmd.Contains(" \"\"") || cmd.Contains(" ''")))
                return "Use read_file to read a file, with its line range. An empty grep pattern is just a way to dump the whole file.";

            if (!cmd.Contains(' ') && LooksLikeFilePath(cmd))
                return $"'{cmd}' looks like a file path. Use read_file to read file contents — do not pass file paths to run_command.";

            return null;
        }
        catch { return null; }
    }

    private static readonly HashSet<string> fileReaders = ["cat", "head", "tail", "sed", "awk", "type", "less", "more", "nl", "bat", "tac"];

    // sed -i edits the file in place, so it writes rather than reads.
    private static bool IsFileReader(string firstToken, string cmd) =>
        fileReaders.Contains(firstToken) && !(firstToken == "sed" && Regex.IsMatch(cmd, @"\s-[A-Za-z]*i"));

    // A real output redirection to a file (> or >>), ignoring quoted text, fd duplication (2>&1) and /dev/null.
    private static readonly Regex fileRedirect = new(@"(?<!&)>{1,2}\s*(?!&)(?!/dev/null\b)\S", RegexOptions.Compiled);
    private static readonly Regex quotedText = new(@"'[^']*'|""[^""]*""", RegexOptions.Compiled);

    private static bool WritesToFile(string cmd) => fileRedirect.IsMatch(quotedText.Replace(cmd, "''"));

    // Tolerates global options (git -C dir commit) and chaining (cd x && git commit).
    private static readonly Regex shellGitCommit = new(@"(^|[;&|(\s])git(\s+(-C\s+\S+|-c\s+\S+|--[\w-]+(=\S+)?))*\s+commit(\s|$)", RegexOptions.Compiled);

    private static bool LooksLikeFilePath(string cmd)
    {
        string ext = Path.GetExtension(cmd);
        if (string.IsNullOrEmpty(ext))
            return false;
        return ext.ToLowerInvariant() is ".cs" or ".xaml" or ".json" or ".xml" or ".md" or ".txt"
            or ".js" or ".ts" or ".tsx" or ".css" or ".html" or ".yml" or ".yaml"
            or ".csproj" or ".sln" or ".config" or ".toml" or ".py" or ".sh" or ".ps1";
    }

    private static string? CheckDirty(string argsJson, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        if (!string.IsNullOrEmpty(path) && fileState.DirtyFiles.ContainsKey(path))
            return $"[Blocked] '{path}' has been modified this session. You must call read_file on it before making further changes.";
        return null;
    }

    private static void ClearDirtyAndFailures(string argsJson, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        if (!string.IsNullOrEmpty(path))
        {
            fileState.DirtyFiles.TryRemove(path, out _);
            fileState.EditFailures.TryRemove(path, out _);
        }
    }

    // After two failures in a row the model is told to stop and re-read.
    private static string? TrackEditResult(string argsJson, string result, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        if (string.IsNullOrEmpty(path))
            return null;

        bool isEditFailure = result.Contains("out of range", StringComparison.OrdinalIgnoreCase)
                          || result.Contains("requires start_line", StringComparison.OrdinalIgnoreCase)
                          || result.Contains("No changes made", StringComparison.OrdinalIgnoreCase);

        if (isEditFailure)
        {
            int count = fileState.EditFailures.AddOrUpdate(path, 1, (_, c) => c + 1);
            if (count >= 2)
                return result + $"\n\n[BLOCKED] edit_file has failed {count} times on '{path}'. You MUST call read_file on this file to get its current line numbers before attempting any further edits to it.";
        }
        else if (!result.StartsWith("[Error:", StringComparison.OrdinalIgnoreCase))
        {
            // A Coder's edit stales its parent's read ranges as well.
            fileState.EditFailures.TryRemove(path, out _);
            fileState.DirtyFiles.TryAdd(path, 0);
            fileState.InvalidateFile(path);
        }

        return null;
    }

    private static void MarkWriteDirty(string argsJson, string result, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        if (!string.IsNullOrEmpty(path) && result.StartsWith("Successfully", StringComparison.OrdinalIgnoreCase))
        {
            fileState.DirtyFiles.TryAdd(path, 0);
            fileState.Root.CreatedFiles.TryAdd(path, 0);
            fileState.InvalidateFile(path);
        }
    }

    private static readonly Regex typeDeclaration = new(@"\b(?:class|struct|interface|enum|record)\s+([A-Za-z_]\w*)", RegexOptions.Compiled);

    // The server can't see the client's disk, so existence is probed with a read; a description alone didn't stop it.
    private static async Task<string?> BlockExistingOrDuplicate(string argsJson, WebSocket ws, ILogger log, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        if (string.IsNullOrEmpty(path) || fileState.Root.CreatedFiles.ContainsKey(path))
            return null;

        string read = await Forward(ws, log, "read_file", JsonSerializer.Serialize(new { path }), "path");
        bool exists = !read.StartsWith("[Error", StringComparison.OrdinalIgnoreCase);
        if (exists)
            return $"[Blocked] '{path}' already exists. Change it with edit_file; write_file only creates new files.";

        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            string content = doc.RootElement.TryGetProperty("content", out JsonElement ce) ? ce.GetString() ?? "" : "";
            if (content.Contains("partial ", StringComparison.Ordinal))
                return null;

            foreach (string typeName in typeDeclaration.Matches(content).Select(m => m.Groups[1].Value).Distinct())
            {
                string pattern = $@"\b(class|struct|interface|enum|record)\s+{typeName}\b";
                string hits = await Forward(ws, log, "search_files", JsonSerializer.Serialize(new { pattern, glob = "*.cs" }), "pattern");
                string? first = hits.Split('\n').FirstOrDefault(l => Regex.IsMatch(l, @"^\S.*:\d+:"));
                if (first is not null)
                    return $"[Blocked] '{typeName}' is already declared: {first.Trim()}. Edit that file, reuse the type, or choose a different name — do not create a second one.";
            }
        }
        catch (Exception ex) { log.LogWarning(ex, "[Client] Duplicate-type check failed for {Path}; allowing the write.", path); }
        return null;
    }

    private static string ExtractToolPath(string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            return (doc.RootElement.TryGetProperty("path", out JsonElement pe) ? pe.GetString() ?? "" : "").Trim();
        }
        catch { return ""; }
    }

    // Only within the same user turn, and never after an edit, so a legitimate re-read still goes through.
    private static string? CheckRedundantRead(string argsJson, FileToolState fileState, LLM.Thread epochThread)
    {
        string path = ExtractToolPath(argsJson);
        if (string.IsNullOrEmpty(path))
            return null;
        // Edited since, so a fresh read is legitimate.
        if (fileState.DirtyFiles.ContainsKey(path))
            return null;
        if (!fileState.ReadRanges.TryGetValue(path, out List<(int Start, int End, int Turn)>? ranges) || ranges is null)
            return null;

        int turn = epochThread.TurnSerial;
        (int reqStart, int reqEnd) = Read.ExtractRange(argsJson);
        // The same algorithm as the server disk, so both filesystems dedup identically.
        List<(int Start, int End)> thisTurn;
        lock (ranges)
            thisTurn = ranges.Where(r => r.Turn == turn).Select(r => (r.Start, r.End)).ToList();
        return FileSnapshots.RedundancyNudge(path, thisTurn, reqStart, reqEnd);
    }

    private static string ReadCardMarker(string argsJson, string markerType)
    {
        try
        {
            string file = Path.GetFileName(ExtractToolPath(argsJson).Trim('"', '\'', ' ', '\\'))
                .Replace("--", "&#45;&#45;");
            if (string.IsNullOrWhiteSpace(file))
                file = "file";
            (int start, int end) = Read.ExtractRange(argsJson);
            string range = start == 1 && end == int.MaxValue ? ""
                         : end == int.MaxValue               ? $" ({start}-end)"
                         :                                     $" ({start}-{end})";
            return $"<!--ari-tool-{markerType}:read_file:{file}{range}-->";
        }
        catch { return $"<!--ari-tool-{markerType}:read_file:file-->"; }
    }

    // Before the round trip, so the client never ships bytes the model shouldn't receive.
    private static string? CheckReadWindow(string argsJson, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        fileState.KnownLineCounts.TryGetValue(path, out int known);
        return Read.CheckWindow(argsJson, path, known, fileState.PreviewedFiles.ContainsKey(path));
    }

    // A full read of a small file is cheaper than the preview-then-read round trip.
    private const int DIRECT_READ_LINES = Read.WINDOW_LINES;

    // Large files only: the model sees the length and outline and picks a range before pulling content.
    private static async Task<string?> PreviewBeforeRead(string argsJson, WebSocket ws, ILogger log, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        if (string.IsNullOrEmpty(path) || fileState.PreviewedFiles.ContainsKey(path))
            return null;

        // A targeted range read is exactly what the gate exists to encourage.
        (int reqStart, int reqEnd) = Read.ExtractRange(argsJson);
        bool ranged = !(reqStart == 1 && reqEnd == int.MaxValue);
        if (ranged)
            return null;

        string outline = BuildClientPreview(path, await Forward(ws, log, "preview_file", JsonSerializer.Serialize(new { path }), "path"));
        if (!outline.StartsWith("[preview:"))
            return null;

        fileState.PreviewedFiles.TryAdd(path, 0);

        // A small file is served whole, with no second round trip.
        Match lc = Regex.Match(outline, @"—\s*(\d+)\s+lines");
        if (lc.Success && int.TryParse(lc.Groups[1].Value, out int lines))
        {
            fileState.KnownLineCounts[path] = lines;
            if (lines <= DIRECT_READ_LINES)
                return null;
        }

        return $"{outline}\n\n[Note: you called read_file on {path} before previewing it, so the preview " +
               $"is shown above. Now call read_file on {path} with start_line/end_line (at most " +
               $"{Read.WINDOW_LINES} lines per call) to read only the section you need; consecutive windows " +
               $"stack in your context as one continuous view.]";
    }

    // The client returns raw content and the outline is built here, so there is one extractor.
    private static string BuildClientPreview(string path, string clientRaw)
    {
        const string TAG = "[rawpreview]";
        if (!clientRaw.StartsWith(TAG))
            return clientRaw;

        int nl = clientRaw.IndexOf('\n');
        string header  = nl >= 0 ? clientRaw.Substring(0, nl) : clientRaw;
        string content = nl >= 0 ? clientRaw.Substring(nl + 1) : "";
        long   bytes   = 0;
        Match    m       = Regex.Match(header, @"(\d+)");
        if (m.Success)
            long.TryParse(m.Value, out bytes);

        string[] lines = content.Split('\n');
        return PreviewFormatter.Build(path, lines, bytes);
    }

    private static void MarkPreviewed(string argsJson, string result, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        if (!string.IsNullOrEmpty(path) && result.StartsWith("[preview:"))
            fileState.PreviewedFiles.TryAdd(path, 0);
    }

    private static void RecordRead(string argsJson, FileToolState fileState, LLM.Thread epochThread)
    {
        string path = ExtractToolPath(argsJson);
        if (string.IsNullOrEmpty(path))
            return;
        (int start, int end) = Read.ExtractRange(argsJson);
        List<(int Start, int End, int Turn)> ranges = fileState.ReadRanges.GetOrAdd(path, _ => new List<(int, int, int)>());
        lock (ranges)
            ranges.Add((start, end, epochThread.TurnSerial));
    }

    // One oversized read dumps thousands of uncached tokens into every following step.
    private const int MAX_READ_CHARS = 24000;

    private static string? ReadPostHook(string argsJson, string result, FileToolState fileState, LLM.Thread epochThread)
    {
        ClearDirtyAndFailures(argsJson, fileState);

        if (result.Length <= MAX_READ_CHARS)
        {
            RecordRead(argsJson, fileState, epochThread);
            return null;
        }

        // Cut on a line boundary so numbered lines stay intact.
        int cut = result.LastIndexOf('\n', Math.Min(MAX_READ_CHARS, result.Length - 1));
        if (cut <= 0)
            cut = Math.Min(MAX_READ_CHARS, result.Length);
        return result[..cut] +
               "\n```\n[Truncated to keep context lean — this read was large. Read a narrower range with start_line/end_line, or use search_files to jump straight to what you need.]";
    }

    // Read from the client with the line numbers stripped, so revert writes back exactly what was there.
    private static async Task EnsureSnapshot(string argsJson, WebSocket ws, ILogger log, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        if (string.IsNullOrEmpty(path) || fileState.Snapshots.ContainsKey(path))
            return;
        try
        {
            string readResult = await Forward(ws, log, "read_file", JsonSerializer.Serialize(new { path }), "path");
            string? raw = TryExtractRawContent(readResult);
            if (raw is not null)
            {
                fileState.Snapshots[path] = raw;
                log.LogInformation("[Client] Snapshot captured for {Path} ({Bytes} bytes) before first edit.", path, raw.Length);
            }
            else
            {
                log.LogWarning("[Client] Could not capture pre-edit snapshot for {Path} — revert_file will be unavailable for it.", path);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "[Client] Snapshot capture failed for {Path}.", path);
        }
    }

    // Null when the result doesn't look like a full read, so a revert can never write garbage.
    private static string? TryExtractRawContent(string readResult)
    {
        if (readResult.StartsWith("[Error", StringComparison.Ordinal))
            return null;
        int fenceStart = readResult.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart < 0)
            return null;
        int bodyStart = readResult.IndexOf('\n', fenceStart);
        if (bodyStart < 0)
            return null;
        int fenceEnd = readResult.LastIndexOf("\n```", StringComparison.Ordinal);
        if (fenceEnd <= bodyStart)
            return null;

        string[] lines = readResult[(bodyStart + 1)..fenceEnd].Split('\n');
        StringBuilder sb = new StringBuilder();
        Regex numbered = new Regex(@"^\s{0,7}\d+: ?");
        int matched = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            Match m = numbered.Match(lines[i]);
            if (m.Success)
                matched++;
            if (i > 0)
                sb.Append('\n');
            sb.Append(m.Success ? lines[i][m.Length..] : lines[i]);
        }
        // Otherwise this isn't the expected format, and a revert would write garbage.
        return matched >= lines.Length * 0.9 ? sb.ToString() : null;
    }

    private static async Task<string?> RevertFromSnapshot(string argsJson, WebSocket ws, ILogger log, FileToolState fileState)
    {
        string path = ExtractToolPath(argsJson);
        if (string.IsNullOrEmpty(path))
            return "[Error: revert_file requires a non-empty 'path'.]";
        if (!fileState.Snapshots.TryGetValue(path, out string? snapshot))
            return $"[Error: no pre-edit snapshot exists for '{path}' in this task — either it has not been " +
                   "edited here, or the snapshot could not be captured. Read the file and repair it with " +
                   "edit_file instead, or report the file's state honestly in your summary.]";

        string result = await Forward(ws, log, "write_file", JsonSerializer.Serialize(new { path, content = snapshot }), "path");
        if (!result.StartsWith("Successfully", StringComparison.OrdinalIgnoreCase))
            return $"[Error: revert of '{path}' failed — {result}]";

        // The file changed on disk again, so it stays dirty and the next edit needs a fresh read.
        fileState.EditFailures.TryRemove(path, out _);
        fileState.DirtyFiles.TryAdd(path, 0);
        fileState.InvalidateFile(path);
        int lineCount = snapshot.Length == 0 ? 0 : snapshot.Split('\n').Length;
        return $"Reverted '{path}' to its pre-edit snapshot ({lineCount} lines). All edits made this task are " +
               "undone. Read the range you need, then redo the change from scratch.";
    }
    /// ##########################


    /// ##########################
    ///     End guardrail helpers
    /// ##########################
    // Capped, because it goes into every turn as persistent context.
    private static string BuildProjectMap(List<string> files)
    {
        if (files.Count == 0)
            return "";
        const int CAP = 200;
        IEnumerable<string> sorted = files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(CAP);
        string body = string.Join("\n", sorted);
        if (files.Count > CAP)
            body += $"\n... ({files.Count - CAP} more — use find_files / list_directory to explore)";
        return $"The project contains {files.Count} source files:\n{body}";
    }

    private static string RunCommandMarker(string argsJson, string markerType)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            string cmd = doc.RootElement.TryGetProperty("command", out JsonElement ce) ? ce.GetString() ?? "" : "";
            cmd = cmd.Replace("\r", " ").Replace("\n", " ").Trim();
            if (cmd.Length > 60)
                cmd = cmd[..60] + "…";
            // The marker grammar uses : > | and -- as delimiters.
            string safe = cmd.Replace("--", "&#45;&#45;").Replace(":", "∶").Replace(">", "&gt;").Replace("|", "¦");
            if (string.IsNullOrWhiteSpace(safe))
                safe = "command";
            return $"<!--ari-tool-{markerType}:run_command:{safe}-->";
        }
        catch { return $"<!--ari-tool-{markerType}:run_command:command-->"; }
    }

    // Read straight from the text, so the filename shows even when the JSON is incomplete.
    private static string EditLabel(string argsJson)
    {
        Match m = Regex.Match(argsJson, "\"path\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
        if (!m.Success)
            return "file";
        string path = m.Groups[1].Value.Replace("\\\\", "\\").Replace("\\\"", "\"").Replace("\\/", "/");
        try
        {
            string f = Path.GetFileName(path.Trim());
            return string.IsNullOrEmpty(f) ? "file" : f.Replace("--", "&#45;&#45;");
        }
        catch { return "file"; }
    }

    // Edits are line-range anchored, single or batched.
    private static (int Added, int Removed) EditCounts(JsonElement root)
    {
        static int Lines(string s) => s.Length == 0 ? 0 : s.Split('\n').Length;

        if (root.TryGetProperty("edits", out JsonElement edits) && edits.ValueKind == JsonValueKind.Array)
        {
            int a = 0, r = 0;
            foreach (JsonElement e in edits.EnumerateArray())
            {
                a += Lines(e.TryGetProperty("new_string", out JsonElement n) ? n.GetString() ?? "" : "");
                if (e.TryGetProperty("start_line", out JsonElement sl) && sl.TryGetInt32(out int s) &&
                    e.TryGetProperty("end_line",   out JsonElement el) && el.TryGetInt32(out int en) && en >= s)
                    r += en - s + 1;
            }
            return (a, r);
        }

        int added = Lines(root.TryGetProperty("new_string", out JsonElement ns) ? ns.GetString() ?? "" : "");
        int removed = 0;
        if (root.TryGetProperty("start_line", out JsonElement s0) && s0.TryGetInt32(out int start) &&
            root.TryGetProperty("end_line",   out JsonElement e0) && e0.TryGetInt32(out int end) && end >= start)
            removed = end - start + 1;
        return (added, removed);
    }

    private static string BuildPatch(string newStr)
    {
        StringBuilder sb = new StringBuilder();
        foreach (string line in newStr.Split('\n'))
            sb.Append('+').AppendLine(line);
        return sb.ToString();
    }

    // A mis-parsed call with an empty path would make the client operate on the project root.
    private static readonly Dictionary<string, string[]> requiredToolArgs = new(StringComparer.Ordinal)
    {
        ["preview_file"] = new[] { "path" },
        ["read_file"]    = new[] { "path" },
        ["edit_file"]    = new[] { "path" },
        ["write_file"]   = new[] { "path" },
        ["delete_file"]  = new[] { "path" },
        ["revert_file"]  = new[] { "path" },
        ["move_file"]    = new[] { "source", "destination" },
        ["search_files"] = new[] { "pattern" },
        ["find_files"]   = new[] { "pattern" },
        ["run_command"]  = new[] { "command" },
    };

    private static string? CheckRequiredArgs(string name, string argsJson)
    {
        if (!requiredToolArgs.TryGetValue(name, out string[]? required))
            return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            foreach (string field in required)
            {
                string? v = doc.RootElement.TryGetProperty(field, out JsonElement el) && el.ValueKind == JsonValueKind.String
                    ? el.GetString() : null;
                if (string.IsNullOrWhiteSpace(v))
                    return $"[Error: {name} requires a non-empty '{field}' argument — the call was not sent to the client. Re-issue the call with '{field}' set.]";
            }
            return null;
        }
        catch
        {
            return $"[Error: {name} arguments were not valid JSON — the call was not sent to the client. Re-issue the call in the documented format.]";
        }
    }

    private static string ImageType(string path) => Path.GetExtension(path).TrimStart('.').ToLowerInvariant() switch
    {
        "png"           => "image/png",
        "jpg" or "jpeg" => "image/jpeg",
        "gif"           => "image/gif",
        "webp"          => "image/webp",
        "bmp"           => "image/bmp",
        _               => ""
    };

    private static void RegisterTool(
        LLM.Thread thread, WebSocket ws, ILogger log,
        string name, string description, object parameters,
        string displayVerb, string displayDoneVerb, string labelField,
        Func<string, string>? customDisplay     = null,
        Func<string, string>? customDisplayDone = null,
        Func<string, string?>? preCheck         = null,
        Func<string, string, string?>? postHook = null,
        Func<string, Task<string?>>? divert     = null,
        Func<string, Task>? preForward          = null)
    {
        Func<string, string> MakeDisplay(string verb, string markerType) => argsJson =>
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(argsJson);
                string label = doc.RootElement.TryGetProperty(labelField, out JsonElement el) ? el.GetString() ?? "" : "";
                label = Path.GetFileName(label.Trim('"', '\'', ' ', '\\')).Replace("--", "&#45;&#45;");
                if (string.IsNullOrWhiteSpace(label))
                    label = "file";
                return $"<!--ari-tool-{markerType}:{name}:{label}-->";
            }
            catch { return $"<!--ari-tool-error:{name}:failed to parse tool args (malformed JSON)-->"; }
        };

        Func<string, string> displayFn     = customDisplay     ?? MakeDisplay(displayVerb,     "start");
        Func<string, string> displayDoneFn = customDisplayDone ?? MakeDisplay(displayDoneVerb, "end");

        // Line counts animate as new_string or content stream in.
        Func<string, string?>? streamingDisplayFn = (name is "edit_file" or "write_file")
            ? partialJson =>
            {
                string path = PartialJsonExtractString(partialJson, "path");
                if (string.IsNullOrEmpty(path))
                    return null;
                string label = System.IO.Path.GetFileName(path.Trim('"', '\'', ' ', '\\')).Replace("--", "&#45;&#45;");
                if (name == "edit_file")
                {
                    int added = PartialJsonCountNewlines(partialJson, "new_string");
                    return $"<!--ari-tool-start:edit_file:{label}|+{added}-->";
                }
                else // write_file
                {
                    int added = PartialJsonCountNewlines(partialJson, "content");
                    return $"<!--ari-tool-start:write_file:{label}|+{added}-->";
                }
            }
            : null;

        thread.RegisterTool(
            name,
            new { type = "function", function = new { name, description, parameters } },
            async argsJson =>
            {
                argsJson = NormalizePathArg(argsJson);

                // An empty path would make the client operate on the project root.
                if (CheckRequiredArgs(name, argsJson) is { } argErr)
                    return argErr;

                if (preCheck is not null)
                {
                    string? block = preCheck(argsJson);
                    if (block is not null)
                        return block;
                }

                // May answer with a different round trip, such as the preview for an un-previewed read.
                if (divert is not null)
                {
                    string? diverted = await divert(argsJson);
                    if (diverted is not null)
                        return diverted;
                }

                if (preForward is not null)
                    await preForward(argsJson);

                // As text, a picture came back as a few unreadable characters and she described one she had never seen.
                if (name == "read_file" && ImageType(ExtractToolPath(argsJson)) is { Length: > 0 } picture)
                {
                    try { return ToolResult.AsImage(await new ClientFileSystem(ws, log).ReadBytes(ExtractToolPath(argsJson)), picture); }
                    catch (IOException) { /* a pasted picture is only in the scratchpad, looked for below */ }
                }

                string result = await Forward(ws, log, name, argsJson, labelField);

                // A pasted image lives in the server scratchpad, never the client's project, so the client always reports it missing.
                bool wasNotFound = result.StartsWith("[Error: File not found", StringComparison.OrdinalIgnoreCase);
                if (name == "read_file" && wasNotFound)
                {
                    string scratchPath = Path.Combine(Paths.ScratchpadDir(thread.Key), Path.GetFileName(ExtractToolPath(argsJson)));
                    if (File.Exists(scratchPath))
                    {
                        byte[] bytes = await File.ReadAllBytesAsync(scratchPath);
                        string mime = ImageType(scratchPath);
                        return mime.Length > 0 ? ToolResult.AsImage(bytes, mime) : ToolResult.AsText(Encoding.UTF8.GetString(bytes));
                    }
                }

                if (postHook is not null)
                {
                    string? modified = postHook(argsJson, result);
                    if (modified is not null)
                        result = modified;
                }

                return result;
            },
            displayFn,
            displayDoneFn,
            streamingDisplayFn);
    }

    // Each operation is forwarded to the desktop client and performed on its machine.
    internal sealed class ClientFileSystem : FileSystem
    {
        private readonly WebSocket ws;
        private readonly ILogger log;
        internal ClientFileSystem(WebSocket ws, ILogger log)
        {
            this.ws = ws;
            this.log = log;
        }

        public override Task<string> Read(string a)    => Forward("read_file", a);
        // A pre-v3 client doesn't know read_bytes and gets a clear error.
        public override async Task<byte[]> ReadBytes(string path)
        {
            string reply = await Forward("read_bytes", JsonSerializer.Serialize(new { path }));
            if (reply.StartsWith("[Error", StringComparison.OrdinalIgnoreCase))
                throw new IOException(reply);
            try { return Convert.FromBase64String(reply.Trim()); }
            catch (FormatException) { throw new IOException($"[Error: the desktop client returned an unreadable byte response for {path} — it may be running an older protocol.]"); }
        }
        // The client returns raw content and the outline is built here, so there is one extractor (#138).
        public override async Task<string> Preview(string a)
            => BuildClientPreview(ExtractToolPath(a), await Forward("preview_file", a));
        public override Task<string> Edit(string a)    => Forward("edit_file", a);
        public override Task<string> Write(string a)   => Forward("write_file", a);
        public override Task<string> Search(string a)  => Forward("search_files", a);
        public override Task<string> Find(string a)    => Forward("find_files", a);
        public override Task<string> List(string a)    => Forward("list_directory", a);
        public override Task<string> Delete(string a)  => Forward("delete_file", a);
        public override Task<string> Move(string a)    => Forward("move_file", a);
        public override Task<string> Run(string a)     => Forward("run_command", a);

        private static string LabelField(string tool) => tool switch
        {
            "search_files" or "find_files" => "pattern",
            "move_file"                    => "source",
            "run_command"                  => "command",
            _                              => "path"
        };

        private Task<string> Forward(string toolName, string argsJson)
            => ClientWebSocket.Forward(ws, log, toolName, NormalizePathArg(argsJson), LabelField(toolName));
    }

    // Shared with the registered thread tools.
    private static async Task<string> Forward(WebSocket ws, ILogger log, string toolName, string argsJson, string labelField)
    {
        // A dead socket fails fast with an error the model can act on, rather than burning the whole timeout.
        if (ws.State != WebSocketState.Open)
        {
            log.LogWarning("[Client] → {Tool} SKIPPED — client socket is {State}.", toolName, ws.State);
            return $"[Error: the desktop client is disconnected, so {toolName} could not run. The client " +
                   "usually reconnects within a few seconds — retry the call once, and if it still fails, " +
                   "stop and tell the user the client connection was lost.]";
        }

        string callId = Guid.NewGuid().ToString("N");
        string label  = ExtractLogLabel(argsJson, labelField);
        TaskCompletionSource<string> tcs = new TaskCompletionSource<string>();
        pendingFileCalls[callId]  = (ws, tcs);
        pendingCallLabels[callId] = label;

        log.LogInformation("[Client] → {Tool}  {Label}  callId={CallId}", toolName, label, callId);
        await Send(ws, new { type = toolName, callId, args = argsJson });

        // run_command can wait on a build plus the user's confirmation, and large writes are slower than reads.
        int timeoutSeconds = toolName switch
        {
            "run_command"               => 900,
            "write_file" or "edit_file" => 90,
            // Unity gets 30 seconds to answer, and the reply still has to come back.
            "local_request"             => 60,
            _                           => 30
        };
        using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        cts.Token.Register(() => tcs.TrySetCanceled());
        try
        {
            string result = await tcs.Task;
            log.LogInformation("[Client] ← {Tool}  {Label}  callId={CallId}  bytes={Bytes}", toolName, label, callId, result.Length);
            return result;
        }
        catch (OperationCanceledException)
        {
            log.LogWarning("[Client] ← {Tool} TIMEOUT  {Label}  callId={CallId}", toolName, label, callId);
            return $"[Error: client did not respond to {toolName} within {timeoutSeconds}s]";
        }
        finally
        {
            pendingFileCalls.TryRemove(callId, out _);
            pendingCallLabels.TryRemove(callId, out _);
        }
    }

    private static string PartialJsonExtractString(string partial, string fieldName)
    {
        int pos = FindJsonFieldValue(partial, fieldName);
        if (pos < 0)
            return "";
        StringBuilder sb = new StringBuilder();
        bool esc = false;
        for (int i = pos; i < partial.Length; i++)
        {
            char c = partial[i];
            if (esc)
            {
                sb.Append(c == 'n' ? '\n' : c == 't' ? '\t' : c == 'r' ? '\r' : c);
                esc = false;
            }
            else if (c == '\\')
                esc = true;
            else if (c == '"')
                break;
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static int PartialJsonCountNewlines(string partial, string fieldName)
    {
        int pos = FindJsonFieldValue(partial, fieldName);
        if (pos < 0)
            return 0;
        int count = 0;
        bool esc = false;
        for (int i = pos; i < partial.Length; i++)
        {
            char c = partial[i];
            if (esc)
            {
                if (c == 'n')
                    count++;
                esc = false;
            }
            else if (c == '\\')
                esc = true;
            else if (c == '"')
                break;
        }
        return count;
    }

    private static int FindJsonFieldValue(string partial, string fieldName)
    {
        foreach (string pattern in new[] { $"\"{fieldName}\":\"", $"\"{fieldName}\": \"" })
        {
            int idx = partial.IndexOf(pattern, StringComparison.Ordinal);
            if (idx >= 0)
                return idx + pattern.Length;
        }
        return -1;
    }

    private sealed class ConnectionState { public string Root { get; set; } = ""; }

    private static async Task ReceiveLoop(
        WebSocket ws, LLMModule llm, LLM.Thread initialThread,
        string initialThreadKey, List<string> fileTree, ConnectionState state,
        FileToolState fileState, ILogger log, Guid connId, System.Security.Claims.ClaimsPrincipal user, IServiceProvider services)
    {
        LLM.Thread codeThread = initialThread;
        string         threadKey  = initialThreadKey;
        byte[] buffer = new byte[64 * 1024];

        try { await Inner(); }
        finally
        {
            UnregisterIfOwner(codeThread, connId, log);
        }
        return;

        async Task Inner()
        {
            while (ws.State == WebSocketState.Open)
            {
                using MemoryStream ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    ms.Write(buffer, 0, result.Count);
                    // Nobody legitimately sends more than this in one message.
                    if (ms.Length > 16 * 1024 * 1024)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big", CancellationToken.None);
                        return;
                    }
                }
                while (!result.EndOfMessage);

                // Signing out, or an admin ending the session, must also end this connection.
                if (user.FindFirst(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti)?.Value is { } jti
                    && services.GetService(typeof(Auth.UserStore)) is Auth.UserStore sessions && !Auth.AuthMiddleware.SessionStillOpen(jti, sessions))
                {
                    await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "signed out", CancellationToken.None);
                    return;
                }

                string json = Encoding.UTF8.GetString(ms.ToArray());
                JsonDocument doc;
                try   { doc = JsonDocument.Parse(json); }
                catch (Exception ex)
                {
                    log.LogError(ex, "[Client] Failed to parse JSON");
                    continue;
                }

                using (doc)
                {
                    string type = doc.RootElement.TryGetProperty("type", out JsonElement typeEl) ? typeEl.GetString() ?? "" : "";
                    log.LogInformation("[Client] Message type: {Type}", type);

                    switch (type)
                    {
                        case "tree":
                            state.Root = doc.RootElement.TryGetProperty("root", out JsonElement rootEl) ? rootEl.GetString() ?? "" : "";
                            if (doc.RootElement.TryGetProperty("tree", out JsonElement treeEl))
                            {
                                fileTree.Clear();
                                foreach (JsonElement f in treeEl.EnumerateArray())
                                {
                                    string? p = f.GetString();
                                    if (p is not null)
                                        fileTree.Add(p);
                                }
                            }

                            if (doc.RootElement.TryGetProperty("threadKey", out JsonElement bindKeyEl))
                            {
                                string bindKey = bindKeyEl.GetString() ?? "";
                                if (!string.IsNullOrWhiteSpace(bindKey) && bindKey != threadKey && !Auth.ThreadAccess.CanUse(user, llm, bindKey))
                                    log.LogWarning("[Client] Refused rebinding to thread {New}: it belongs to someone else.", bindKey);
                                else if (!string.IsNullOrWhiteSpace(bindKey) && bindKey != threadKey)
                                {
                                    log.LogInformation("[Client] Rebinding tools from {Old} → {New}", threadKey, bindKey);
                                    UnregisterIfOwner(codeThread, connId, log);
                                    codeThread = llm.GetOrCreateCodeThread(bindKey);
                                    codeThread.OwnerId ??= user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
                                    FileToolState reboundFileState = threadFileState.GetOrAdd(bindKey, _ => new FileToolState());
                                    RegisterTools(codeThread, ws, log, reboundFileState, connId);
                                    threadKey = bindKey;
                                }
                            }

                            string conventions = ConventionsStore.Get();
                            string? projectRules = doc.RootElement.TryGetProperty("projectRules", out JsonElement prEl) ? prEl.GetString()?.Trim() : null;
                            // Omitted: the desktop sends a lazy skeleton through /systemContext instead, saving ~800 tokens a message.
                            llm.SetCodeThreadContext(
                                threadKey,
                                projectMap:   null,
                                conventions:  string.IsNullOrWhiteSpace(conventions) ? null : conventions.Trim(),
                                rules:        string.IsNullOrWhiteSpace(projectRules) ? null : projectRules);

                            if (user.IsAdmin())
                                GiveUnityTools(codeThread, fileTree);
                            log.LogInformation("[Client] Tree received: {Count} files, bound to thread {Key}", fileTree.Count, threadKey);
                            await Send(ws, new { type = "tree_ack", count = fileTree.Count });
                            break;

                        case "file_content":
                            if ((doc.RootElement.TryGetProperty("callId", out JsonElement cidEl) || doc.RootElement.TryGetProperty("call_id", out cidEl))
                                && doc.RootElement.TryGetProperty("content", out JsonElement contentEl))
                            {
                                string callId  = cidEl.GetString()     ?? "";
                                string content = contentEl.GetString() ?? "";
                                string flabel  = pendingCallLabels.TryGetValue(callId, out string? fl) ? fl : "";
                                log.LogInformation("[Client] ← file_content  {Label}  callId={CallId}  bytes={Bytes}  pending={Pending}", flabel, callId, content.Length, pendingFileCalls.ContainsKey(callId));
                                if (pendingFileCalls.TryGetValue(callId, out (WebSocket Ws, TaskCompletionSource<string> Tcs) pending) && ReferenceEquals(pending.Ws, ws))
                                    pending.Tcs.TrySetResult(content);
                                else
                                    log.LogWarning("[Client] ← file_content  callId={CallId}  NO PENDING CALL", callId);
                            }
                            break;

                        case "file_error":
                            if ((doc.RootElement.TryGetProperty("callId", out JsonElement ecidEl) || doc.RootElement.TryGetProperty("call_id", out ecidEl))
                                && doc.RootElement.TryGetProperty("error", out JsonElement errEl))
                            {
                                string callId = ecidEl.GetString() ?? "";
                                string error  = errEl.GetString()  ?? "";
                                string elabel = pendingCallLabels.TryGetValue(callId, out string? el2) ? el2 : "";
                                log.LogWarning("[Client] ← file_error  {Label}  callId={CallId}  error={Error}", elabel, callId, error);
                                if (pendingFileCalls.TryGetValue(callId, out (WebSocket Ws, TaskCompletionSource<string> Tcs) pending) && ReferenceEquals(pending.Ws, ws))
                                    pending.Tcs.TrySetResult($"[Error: {SanitizeClientError(error)}]");
                            }
                            break;

                        default:
                            log.LogWarning("[Client] Unknown message type: {Type}", type);
                            break;
                    }
                }
            }
        }
    }

    // Models sometimes include quotes inside the path value.
    private static string NormalizePathArg(string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (!doc.RootElement.TryGetProperty("path", out JsonElement pathEl))
                return argsJson;
            string raw  = pathEl.GetString() ?? "";
            string clean = raw.Trim('"', '\'', ' ', '\\');
            if (clean == raw)
                return argsJson;

            Dictionary<string, JsonElement> rebuilt = new Dictionary<string, JsonElement>();
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                rebuilt[prop.Name] = prop.Value;

            using MemoryStream ms = new MemoryStream();
            using Utf8JsonWriter writer = new Utf8JsonWriter(ms);
            writer.WriteStartObject();
            foreach (KeyValuePair<string, JsonElement> kv in rebuilt)
            {
                if (kv.Key == "path")
                    writer.WriteString("path", clean);
                else
                {
                    writer.WritePropertyName(kv.Key);
                    kv.Value.WriteTo(writer);
                }
            }
            writer.WriteEndObject();
            writer.Flush();
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch { return argsJson; }
    }

    // An ENOENT carries the possibly corrupted path back to the model, which then repeats it.
    private static string SanitizeClientError(string error)
    {
        if (error.Contains("ENOENT", StringComparison.OrdinalIgnoreCase))
            return "File not found. Check the path is correct and relative to the project root.";

        if (error.Contains("EACCES", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("EPERM",  StringComparison.OrdinalIgnoreCase))
            return "Permission denied accessing that file.";

        return error;
    }

    private static string ExtractLogLabel(string argsJson, string labelField)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            string value = doc.RootElement.TryGetProperty(labelField, out JsonElement el) ? el.GetString() ?? "" : "";
            return string.IsNullOrWhiteSpace(value) ? "" : Path.GetFileName(value);
        }
        catch { return ""; }
    }

    private static async Task Send(WebSocket ws, object payload)
    {
        if (ws.State != WebSocketState.Open)
            return;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }
    /// ##########################
}
