using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

public sealed class PhaseConfig
{
    [JsonPropertyName("systemPrompt")]     public string  SystemPrompt     { get; init; } = "";
    [JsonPropertyName("temperature")]      public double? Temperature      { get; init; }
    [JsonPropertyName("topP")]             public double? TopP             { get; init; }
    [JsonPropertyName("topK")]             public int?    TopK             { get; init; }
    [JsonPropertyName("minP")]             public double? MinP             { get; init; }
    [JsonPropertyName("repeatPenalty")]    public double? RepeatPenalty    { get; init; }
    [JsonPropertyName("presencePenalty")]  public double? PresencePenalty  { get; init; }
    [JsonPropertyName("frequencyPenalty")] public double? FrequencyPenalty { get; init; }
}

internal sealed class Coder : Agent
{
    public Coder() { }

    // Coding prompts are verbose and already logged by the pipeline.
    internal override bool SuppressLog => true;

    /// ##########################
    ///     Per-thread code context
    /// ##########################

    private sealed class CodeThreadState
    {
        public string? CodingConventions { get; set; }
        public string? ProjectRules { get; set; }
        public string? ProjectMap { get; set; }
    }

    private readonly ConcurrentDictionary<string, CodeThreadState> threadStates = new();

    private CodeThreadState GetOrCreateState(string threadKey)
        => threadStates.GetOrAdd(threadKey, _ => new CodeThreadState());

    internal void SetThreadContext(string threadKey, string? map, string? conventions, string? rules)
    {
        CodeThreadState s = GetOrCreateState(threadKey);
        s.ProjectMap        = map;
        s.CodingConventions = conventions;
        s.ProjectRules      = rules;
    }

    // They used to be read once at thread start and went stale.
    internal void RefreshConventions(string threadKey, string? conventions)
    {
        string? text = string.IsNullOrWhiteSpace(conventions) ? null : conventions.Trim();
        CodeThreadState s = GetOrCreateState(threadKey);
        if (string.Equals(s.CodingConventions, text, StringComparison.Ordinal))
            return;
        s.CodingConventions = text;
    }

    private static string BuildStaticContext(CodeThreadState s)
    {
        StringBuilder sb = new();
        void Block(string title, string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return;
            sb.Append("\n\n").Append(title).Append('\n').Append(body.Trim());
        }
        // They ride in the mode block, the last thing the model reads.
        Block("## Project rules",      s.ProjectRules);
        Block("## Project map",        s.ProjectMap);
        return sb.ToString();
    }

    internal override string PersistentContext(Thread thread) => BuildStaticContext(GetOrCreateState(thread.Key)) + ProjectInstructions(thread);

    // The way coding agents read CLAUDE.md or AGENTS.md.
    private static readonly string[] instructionFiles = ["ARI.md", "AGENTS.md", "CLAUDE.md"];
    private const int MAX_INSTRUCTION_CHARS = 8000;
    private readonly ConcurrentDictionary<string, (DateTime Written, string Block)> instructionCache = new();

    private string ProjectInstructions(Thread thread)
    {
        if (thread is not { FilesystemRoot: { Length: > 0 } root, IsRemoteProject: false })
            return "";
        string? path = instructionFiles.Select(f => Path.Combine(root, f)).FirstOrDefault(File.Exists);
        if (path is null)
            return "";
        DateTime written = File.GetLastWriteTimeUtc(path);
        if (instructionCache.TryGetValue(path, out (DateTime Written, string Block) cached) && cached.Written == written)
            return cached.Block;
        string text = File.ReadAllText(path).Trim();
        if (text.Length > MAX_INSTRUCTION_CHARS)
            text = text[..MAX_INSTRUCTION_CHARS] + "\n… (cut short; read the file for the rest)";
        string block = $"\n\n## Project instructions ({Path.GetFileName(path)}, from the project's owner — follow them)\n{text}";
        instructionCache[path] = (written, block);
        return block;
    }

    // #112: a long tool-only exploration needs a heartbeat so the client doesn't think it stalled.
    private DateTime lastNarrationUtc = DateTime.UtcNow;
    private const int NARRATION_INTERVAL_SECONDS = 90;
    private const string NARRATION_NUDGE =
        "[System: Pause and check in. In ONE sentence to the user, say what you've " +
        "learned so far and what you're about to do next and WHY — then continue. This keeps the user " +
        "informed and keeps you anchored to the goal rather than exploring out of habit.]";

    internal override string DynamicContext(Thread thread, bool lastStepToolOnly)
    {
        if (!lastStepToolOnly)
            return "";
        if ((DateTime.UtcNow - lastNarrationUtc).TotalSeconds < NARRATION_INTERVAL_SECONDS)
            return "";
        lastNarrationUtc = DateTime.UtcNow;
        return NARRATION_NUDGE;
    }
    /// ##########################


    /// ##########################
    ///     State machine: per-CodePhase prompt + sampling
    /// ##########################
    [JsonPropertyName("phases")] public Dictionary<string, PhaseConfig>? Phases { get; init; }

    private PhaseConfig? PhaseFor(Thread t)
        => Phases is not null && Phases.TryGetValue(t.Phase.ToString(), out PhaseConfig? p) ? p : null;

    // A trailing system message keeps the base prompt cached across phases.
    internal string? ModePromptFor(Thread thread)
    {
        PhaseConfig? phase = PhaseFor(thread);
        string? mode = phase is null || phase.SystemPrompt.Length == 0
            ? null
            : $"# Mode: {thread.Phase}\n{phase.SystemPrompt}";

        string? conventions = GetOrCreateState(thread.Key).CodingConventions;
        if (string.IsNullOrWhiteSpace(conventions))
            return mode;

        string block = $"# Coding conventions — every line you write or change must follow these\n{conventions}";
        return mode is null ? block : $"{mode}\n\n{block}";
    }

    internal override SamplerSettings ResolveSampler(Thread thread)
    {
        PhaseConfig? p = PhaseFor(thread);
        return p is null
            ? new()
            : new SamplerSettings
            {
                Temperature      = p.Temperature,
                TopP             = p.TopP,
                TopK             = p.TopK,
                MinP             = p.MinP,
                RepeatPenalty    = p.RepeatPenalty,
                PresencePenalty  = p.PresencePenalty,
                FrequencyPenalty = p.FrequencyPenalty,
            };
    }


    // Runs before every tool call on this thread, local or forwarded.
    private sealed class CoderTurnState : ToolTurnState { public int Changes; public DateTime CommandStarted; }
    internal override ToolTurnState NewTurnState() => new CoderTurnState();

    // 0 turns it off.
    private static int CheckInEdits()
    {
        try
        {
            string path = Path.Combine(Paths.PersistentData, "Code.json");
            if (File.Exists(path) && JsonDocument.Parse(File.ReadAllText(path)).RootElement.TryGetProperty("CheckInEdits", out JsonElement e) && e.TryGetInt32(out int n))
                return Math.Max(0, n);
        }
        catch { }
        return 6;
    }

    // The plan already holds the design, so a long step while building is going in circles. Planning keeps the full allowance.
    private const int BUILD_STEP_THINK_TOKENS = 4000;
    internal override int StepThinkLimit(Thread thread) =>
        thread.Phase == CodePhase.Development ? BUILD_STEP_THINK_TOKENS : base.StepThinkLimit(thread);

    internal override string? OnToolCall(Thread thread, ToolTurnState state, string toolName, string callId, string argsJson)
    {
        // A pair programmer doesn't disappear into a long run of changes, but once the owner has approved a plan, building it and fixing what review finds is the job.
        if (state is CoderTurnState running && toolName is "shell" or "run_command" or "run_code")
            running.CommandStarted = DateTime.UtcNow;
        bool buildingApprovedPlan = thread.Phase == CodePhase.Development;
        if (state is CoderTurnState cs && toolName is "edit_file" or "edit_files" or "write_file" or "delete_file" or "move_file"
            && !buildingApprovedPlan && CheckInEdits() is int limit and > 0 && cs.Changes >= limit)
            return $"[System: this change was NOT made. You have made {cs.Changes} file changes this turn, which is the check-in limit. Tell the user in a few plain sentences what you have done so far, what is left, and anything you were unsure about, then ask whether to carry on. Do not call any more edit tools this turn.]";

        // Independent of the plan and build phase.
        if (thread.SafeMode
            && toolName is "edit_file" or "edit_files" or "write_file" or "delete_file" or "move_file" or "build_project")
            return "[System: you are in safemode, editing files is not permitted. if you think this is an error, " +
                   "report back to the user to disable safemode, otherwise keep planning.]";

        if (thread.Phase == CodePhase.Planning
            && toolName is "edit_file" or "edit_files" or "write_file" or "delete_file" or "move_file" or "build_project")
            return "[System: you are in planning mode — either call start_build to implement this directly (for a " +
                   "simple, well-understood change) or finish your plan and call plan_proposed. Editing and building " +
                   "are disabled until you do one of those.]";
        if (thread.Phase == CodePhase.Development && toolName == "plan_proposed")
            return "[System: the plan is already approved — you are building. Use replan only if the plan is wrong.]";
        if (thread.Phase == CodePhase.Planning && toolName == "replan")
            return "[System: you are already in planning — just revise your plan and call plan_proposed.]";
        if (thread.Phase == CodePhase.Development && toolName == "start_build")
            return "[System: you are already building. Use replan if the plan turns out to be wrong.]";
        return null;
    }

    // A script can change source files too: count them as her edits, so the conventions check and the reviewer see them.
    private static string ScriptEdits(Thread thread, DateTime since)
    {
        if (thread.IsRemoteProject || thread.FilesystemRoot is not { } root || since == default)
            return "";
        StringBuilder notes = new();
        try
        {
            foreach (string file in CodeReview.SourceFiles(root).Where(f => File.GetLastWriteTimeUtc(f) >= since))
            {
                string relative = Path.GetRelativePath(root, file);
                thread.TouchedFiles.Add(relative);
                if (ConventionCheck.Review(file) is { } note)
                    notes.Append($"\n{relative}:{note}");
            }
        }
        catch (IOException) { }
        return notes.ToString();
    }

    // So build_project knows what to build.
    internal override string OnToolResult(Thread thread, ToolTurnState state, string toolName, string argsJson, string result)
    {
        if (toolName is "edit_file" or "edit_files" or "write_file"
            && !ToolCallParser.IsError(result) && !result.StartsWith("[System:", StringComparison.Ordinal))
        {
            if (toolName == "edit_files")
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(argsJson);
                    foreach (JsonElement f in doc.RootElement.GetProperty("files").EnumerateArray())
                        if (f.TryGetProperty("path", out JsonElement fp) && fp.GetString() is { Length: > 0 } each)
                            thread.TouchedFiles.Add(each.Trim());
                }
                catch { }
            }
            string? path = ToolCallParser.TryExtractJsonString(argsJson, "path");
            if (!string.IsNullOrWhiteSpace(path))
            {
                thread.TouchedFiles.Add(path.Trim());
                if (thread.FilesystemRoot is { } root && ConventionCheck.Review(Path.GetFullPath(Path.Combine(root, path.Trim()))) is { } note)
                    result += note;
            }
        }
        if (state is CoderTurnState ran && toolName is "shell" or "run_command" or "run_code" && thread.Phase == CodePhase.Development)
            result += ScriptEdits(thread, ran.CommandStarted);
        if (state is CoderTurnState cs && toolName is "edit_file" or "edit_files" or "write_file" or "delete_file" or "move_file"
            && !ToolCallParser.IsError(result) && !result.StartsWith("[System:", StringComparison.Ordinal))
            cs.Changes++;
        return result;
    }


    private sealed record CodePlan(List<string> Decisions, List<CodeStep> Steps);
    private sealed record CodeStep(string File, string Range, string Change);

    private const string SPOKEN_NUDGE =
        "\n\nVOICE CALL. The user is talking to you and your words are read aloud; code, diffs and plans stay on their screen. " +
        "Say what you did or found in one or two plain sentences. No code, file listings, markdown or paths read out letter by letter. Before work that takes a while, say so in a few words.";

    private const int CODE_READ_WINDOW = 500;

    internal async Task<string> RunLoop(
        Thread parent, string threadKey, string prompt, string username,
        string? root, FileSnapshots snapshots, CancellationTokenSource cts, Func<string, Task>? onDelta,
        bool remote = false, string? recallNotes = null, double? recallSeconds = null, string? contextSummary = null,
        Func<string, Task>? onTextDelta = null)
    {
        parent.FilesystemRoot     = remote
            ? (parent.FilesystemRoot is { } bound && Directory.Exists(bound) ? bound : null)
            : root;
        // Server file tools can still be on a remote thread.
        parent.Snapshots       = snapshots;
        snapshots.ReadWindow   = CODE_READ_WINDOW;
        parent.IsRemoteProject = remote;
        parent.Ct              = cts.Token;

        // Both are hot for code, so they skip the request_tools round trip.
        if (!remote && root is not null)
        {
            if (PreloadedTools?.Contains("filesystem_tools", StringComparer.OrdinalIgnoreCase) == true)
                ToolFactories.LoadGroup("filesystem_tools", parent);
            if (PreloadedTools?.Contains("coding_tools", StringComparer.OrdinalIgnoreCase) == true)
                ToolFactories.LoadGroup("coding_tools", parent);
        }
        // They are how a root gets bound, so they don't need one.
        if (PreloadedTools?.Contains("project_tools", StringComparer.OrdinalIgnoreCase) == true)
            ToolFactories.LoadGroup("project_tools", parent);

        parent.TouchedFiles.Clear();

        // Enforced in code, not by asking the model.
        bool editsForbidden = UserForbadeEdits(prompt);

        // build_project's factory skips remote projects, so it's registered here.
        if (remote)
            parent.RegisterTool("build_project", BuildProjectSchema,
                async _ => await BuildRemote(parent, parent.TouchedFiles, cts.Token),
                displayFormatter: _ => "<!--ari-tool-start:build_project:project-->");

        bool bypass = Environment.GetEnvironmentVariable("ARI_GATE_BYPASS") == "1";
    /// ##########################


        /// ##########################
        ///     State transitions (system-driven, not LLM-driven)
        /// ##########################
        // Called the moment the plan is written, while its context is fresh.
        parent.RegisterTool("plan_proposed", planProposedSchema, argsJson =>
        {
            parent.HandoffPayload = ToolCallParser.TryExtractJsonString(argsJson, "payload");
            if (bypass)
            {
                parent.Phase = CodePhase.Development;
                return Task.FromResult<ToolResult>("[System: plan captured — automated run, building now.]");
            }
            parent.PlanProposed = true;
            // A clean boundary: nothing else runs this turn.
            parent.EndTurnNow   = true;
            return Task.FromResult<ToolResult>("[System: plan proposed and captured. STOP now — the user will approve it (then you build) or ask for changes (then you revise). Do not build yet.]");
        });
        parent.RegisterTool("start_build", startBuildSchema, _ =>
        {
            parent.Phase = CodePhase.Development;
            // So she can open what she builds, not just read it back.
            ToolFactories.LoadWithGroup("browser", parent);
            return Task.FromResult<ToolResult>("[System: building now — implement the change directly, then build to verify. " +
                                   "If it turns out bigger than expected, call replan and propose a plan instead.]");
        });
        parent.RegisterTool("replan", replanSchema, argsJson =>
        {
            parent.Phase        = CodePhase.Planning;
            parent.PlanProposed = false;
            parent.EndTurnNow   = true;
            string reason = ToolCallParser.TryExtractJsonString(argsJson, "reason") ?? "";
            return Task.FromResult<ToolResult>($"[System: the plan needs revising — back in planning. Tell the user what you found: {reason}]");
        });

        // The [Mode] prompt carries the behaviour; this is a short reminder.
        string nudge = parent.Phase == CodePhase.Planning
            ? (bypass
                ? "PLANNING (automated run). Explore leanly, then call plan_proposed with a complete payload — it auto-approves and builds."
                : parent.RevisingPlan
                    ? "Your last plan is waiting for a yes, and the user has said something else. Read what they want. A question, or \"show me\": answer it, with a short piece of code when they want to see some; the plan still stands. A change to the plan: one plan_proposed call whose payload is the full revised plan. Go ahead: call start_build and build it. Reuse what you already know."
                    : "You haven't started building. Match what the user is doing. Talking it through (show me, what would it look like, what if, why, which is better): answer right away in the message, with a short code example when they want to see something; no plan, no files. Changing their mind: show the new version, and let the old one go. Telling you exactly what to change, or saying go ahead on something you've worked out together: call start_build and do it. A bigger job where you'd be choosing the approach: explore with read tools, then make one plan_proposed call with the plan as its payload and no prose around it, because they approve the call. Genuinely unclear: ask one question.")
            : "DEVELOPMENT. Build the plan from the [Handoff] payload above — edit one file at a time, then build to verify. If the plan is genuinely wrong, call replan. The reviewer checks for security holes (secrets, unchecked input, missing access checks) and removed why-comments, so write it that way from the start.";
        if (editsForbidden)
            nudge += " [The user has forbidden edits this turn — do not build; plan only.]";

        // Reads don't persist between turns, so the handoff carries the working set.
        string handoff = parent.Phase == CodePhase.Development && !string.IsNullOrWhiteSpace(parent.HandoffPayload)
            ? $"[Handoff — a plan summary, not the code. Build it now: create the NEW files with write_file; for each EXISTING file, preview_file it once then edit. Never preview a NEW file — it does not exist yet.]\n{parent.HandoffPayload}\n\n"
            : "";
        string? modePrompt = ModePromptFor(parent);
        string modeNudge   = modePrompt is not null ? $"{modePrompt}\n\n{nudge}" : nudge;
        if (onTextDelta is not null)
            modeNudge += SPOKEN_NUDGE;
        string response = await Prompt(parent, prompt, new PromptOptions
        {
            Username            = username,
            AugmentedPrompt     = handoff.Length > 0 ? $"{handoff}{prompt}" : null,
            ModeNudge           = modeNudge,
            RecallNotes         = recallNotes,
            RecallSeconds       = recallSeconds,
            ContextSummary      = contextSummary,
            Ct                  = cts.Token,
            UserMessagePreadded = true,
            OnDelta             = onDelta,
            OnTextDelta         = onTextDelta,
        });

        // They asked or discussed something instead of approving. The plan still stands, and it carries what was said since, so approving it builds what they now want.
        if (parent.RevisingPlan && !parent.PlanProposed && parent.Phase == CodePhase.Planning)
        {
            parent.PlanProposed   = true;
            parent.HandoffPayload = $"{parent.HandoffPayload}\n\n[Said since this plan, and it wins where they differ]\nUser: {prompt}\nYou: {response}";
        }
        return response;
        /// ##########################
    }


    /// ##########################
    ///     spawn_coder / build_project tools
    /// ##########################

    internal static readonly object BuildProjectSchema = new
    {
        type = "function",
        function = new
        {
            name = "build_project",
            description = "Build the project(s) containing the files you changed, to verify the edits compile. Call " +
                          "this once all edits are done. Returns compile errors grouped by file, tagged as ones you " +
                          "edited (fix them) or pre-existing (leave them, note them in your summary).",
            parameters = new { type = "object", properties = new { } }
        }
    };

    private static readonly object planProposedSchema = new
    {
        type = "function",
        function = new
        {
            name = "plan_proposed",
            description = "Call this the moment your plan is written and presented, to put it before the user for approval. " +
                          "This ends your turn, so don't build. Your file reads and previews don't carry into the build stage: " +
                          "the payload becomes the build's whole working context, so make it self-contained while you " +
                          "still have everything in front of you.",
            parameters = new
            {
                type = "object",
                properties = new { payload = new { type = "string", description =
                    "The complete handoff for the build stage. Include: the ordered plan (files to create/edit and the " +
                    "change to each), AND the exact contracts the build will rely on — the fields/properties/method " +
                    "signatures of the data types you bind to, the pattern of the exemplar you're imitating, and the exact " +
                    "method/lines you're editing. The build will NOT have your reads, so anything it needs must be here." } },
                required = new[] { "payload" }
            }
        }
    };

    private static readonly object startBuildSchema = new
    {
        type = "function",
        function = new
        {
            name = "start_build",
            description = "Call this when the task is simple enough to implement directly — a small, well-understood, " +
                          "low-risk change (a clear instruction, a fix, a tidy) that doesn't need a plan or the user's " +
                          "approval first. It unlocks your edit tools immediately and you build it in this same turn. " +
                          "For anything substantial, risky, or worth agreeing on first, use plan_proposed instead.",
            parameters = new { type = "object", properties = new { } }
        }
    };
    private static readonly object replanSchema = new
    {
        type = "function",
        function = new
        {
            name = "replan",
            description = "Call this from the build stage to go back to planning — when the approved plan turns out wrong " +
                          "or blocked. Pass what you found so the plan can be revised.",
            parameters = new
            {
                type = "object",
                properties = new { reason = new { type = "string", description = "Why the plan needs revising." } }
            }
        }
    };

    private static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    internal static bool UserForbadeEdits(string prompt) => Regex.IsMatch(prompt, string.Join("|",
        @"\bplanning (phase|only|stage)\b",
        @"\b(just|only) (a )?plan\b",
        @"\bplan (it |this )?(out |first )?only\b",
        @"\bdo ?n[o']t (make|apply|do) (any )?(changes|edits|modifications)\b",
        @"\bdo not (make|apply|do) (any )?(changes|edits|modifications)\b",
        @"\bdo ?n[o']t (edit|change|modify|touch) (any|the|my)? ?(files?|code)\b",
        @"\bdo not (edit|change|modify|touch) (any|the|my)? ?(files?|code)\b",
        @"\bno (changes|edits) (yet|for now)\b",
        @"\bwithout my (explicit )?(permission|approval|say.?so|go.?ahead)\b"),
        RegexOptions.IgnoreCase);

    private static string? SafeAbs(string root, string rel)
    {
        try { return Path.GetFullPath(Path.Combine(root, rel)); } catch { return null; }
    }

    private static string SafeRead(string abs) { try { return File.ReadAllText(abs); } catch { return ""; } }

    private static (string? File, string? Change, string? Range, string? Error) ParseCoderArgs(string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            JsonElement r = doc.RootElement;
            string? file   = r.TryGetProperty("file",   out JsonElement f) ? f.GetString() : null;
            string? change = r.TryGetProperty("change", out JsonElement c) ? c.GetString() : null;
            string? range  = r.TryGetProperty("range",  out JsonElement g) ? g.GetString() : null;
            if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(change))
                return (null, null, null, "[System: spawn_coder needs both 'file' and 'change'.]");
            return (file!.Trim(), change!.Trim(), range?.Trim(), null);
        }
        catch { return (null, null, null, "[System: spawn_coder arguments were not valid JSON — provide 'file' and 'change'.]"); }
    }


    private static string CleanCoderProse(string prose)
    {
        prose = Regex.Replace(prose, "<div class=\"tool-use\">.*?</div>", "", RegexOptions.Singleline);
        prose = Regex.Replace(prose, "<!--ari-.*?-->", "", RegexOptions.Singleline);
        return prose.Trim();
    }

    private static bool ChildEditTrouble(Thread child)
    {
        bool lastMutatingFailed = false;
        foreach (Response r in child.History.OfType<Response>())
            foreach (TraceStep s in r.Trace ?? Enumerable.Empty<TraceStep>())
            {
                if (s.Kind != TraceKind.ToolResult || s.Name is not ("edit_file" or "edit_files" or "write_file" or "revert_file" or "move_file" or "delete_file"))
                    continue;
                string t = (s.Text ?? "").TrimStart();
                lastMutatingFailed = t.StartsWith("[Blocked") || t.StartsWith("[Error") || t.StartsWith("[System") || t.StartsWith("Error");
            }
        return lastMutatingFailed;
    }

    // run_command included so its commands run on the user's machine.
    private static void CopyForwardedCoderTools(Thread from, Thread to)
    {
        if (from.ClientToolCloner is not null && from.ClientToolCloner(to))
            return;
        foreach (string name in new[] { "preview_file", "read_file", "search_files", "find_files", "list_directory", "run_command", "edit_file", "write_file", "delete_file", "move_file", "revert_file" })
            if (from.tools.TryGetValue(name, out (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) t))
                to.tools[name] = t;
    }

    private static bool ChildLandedEdit(Thread child)
    {
        foreach (Response r in child.History.OfType<Response>())
            foreach (TraceStep s in r.Trace ?? Enumerable.Empty<TraceStep>())
            {
                if (s.Kind != TraceKind.ToolResult || s.Name is not ("edit_file" or "edit_files" or "write_file" or "move_file" or "delete_file"))
                    continue;
                string t = (s.Text ?? "").TrimStart();
                if (!t.StartsWith("[Error") && !t.StartsWith("[System") && !t.StartsWith("SAFETY MODE") && !t.StartsWith("Error"))
                    return true;
            }
        return false;
    }

    internal static async Task<string> BuildTouched(HashSet<string> touched, string root, CancellationToken ct)
    {
        if (touched.Count == 0)
            return "[System: no files have been changed yet — make your edits first.]";
        HashSet<string> touchedAbs = touched.Select(f => SafeAbs(root, f) ?? f).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> projects = touchedAbs.Select(f => NearestProject(f, root)).OfType<string>()
                                       .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (projects.Count == 0)
            return "[System: the changed files aren't in a buildable .NET project — skip the build and write your summary.]";

        Dictionary<string, List<string>> errors = new(StringComparer.OrdinalIgnoreCase);
        bool anyRan = false;
        foreach (string proj in projects)
        {
            (bool ran, string output) = await DotnetBuild(proj, ct);
            if (!ran)
                continue;
            anyRan = true;
            foreach (KeyValuePair<string, List<string>> kv in CollectCsErrors(output, root))
            {
                if (!errors.TryGetValue(kv.Key, out List<string>? l))
                    errors[kv.Key] = l = new();
                foreach (string e in kv.Value)
                    if (!l.Contains(e))
                        l.Add(e);
            }
        }
        if (!anyRan)
            return "[System: the project could not be built on this machine — skip the build and write your summary.]";
        if (errors.Count == 0)
            return "Build succeeded — no compile errors.";

        StringBuilder sb = new();
        sb.AppendLine("Build FAILED. Compile errors grouped by file:");
        bool anyYours = false;
        foreach ((string file, List<string> errs) in errors)
        {
            string? absF = SafeAbs(root, file);
            bool yours   = absF is not null && touchedAbs.Contains(absF);
            if (yours)
                anyYours = true;
            sb.AppendLine($"`{file}` {(yours ? "[you edited this file — fix it]" : "[pre-existing — you did NOT touch this file]")}:");
            foreach (string e in errs)
                sb.AppendLine($"  - {e}");
        }
        sb.Append(anyYours
            ? "\nFix the errors in the file(s) YOU edited by spawning coders, then call build_project again."
            : "\nEvery error is in a file you did NOT touch — these are pre-existing (common in a large refactor). Do NOT try to fix them; go straight to your summary and state that these pre-existing build errors remain.");
        return sb.ToString();
    }

    // There's no dotnet on this server for the client's project.
    internal static async Task<string> BuildRemote(Thread parent, HashSet<string> touched, CancellationToken ct)
    {
        if (touched.Count == 0)
            return "[System: no files have been changed yet — make your edits first.]";
        if (!parent.tools.TryGetValue("run_command", out (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) rc))
            return "[System: no run_command tool is available to build on the client — skip the build and write your summary.]";
        ToolResult output = await rc.Execute(JsonSerializer.Serialize(new { command = "dotnet build" }));
        return "Build output from the client (`dotnet build`):\n\n" + output.Text;
    }
    /// ##########################


    /// ##########################
    ///     Execution: file batching, content seeding, build verify
    /// ##########################
    private static void RegisterCoderTools(Thread child, string root, FileSnapshots snapshots, CancellationToken ct)
    {
        ServerFileSystem fs = new(root, ct, snapshots);
        new PreviewFile(fs).Register(child);
        new Read(fs).Register(child);
        new SearchFiles(fs).Register(child);
        new FindFiles(fs).Register(child);
        new EditFile(fs).Register(child);
        new EditFiles(fs).Register(child);
        new WriteFile(fs).Register(child);
        // RevertFile is snapshot-tied, so not via FileSystem yet.
        new RevertFile(root, ct, snapshots).Register(child);
        new DeleteFile(fs).Register(child);
        new MoveFile(fs).Register(child);
        new ListDirectory(fs).Register(child);
        // No pipeline gets a fixed list.
        new ListTools(child).Register(child);
        new RequestTools(child).Register(child);
        new ToolSearch(child).Register(child);
    }

    private static (int Start, int End)? ParseRange(string range, int total)
    {
        if (string.IsNullOrWhiteSpace(range))
            return null;
        MatchCollection m = Regex.Matches(range, @"\d+");
        if (m.Count == 0)
            return null;
        int a = int.Parse(m[0].Value);
        int b = m.Count > 1 ? int.Parse(m[^1].Value) : a;
        a = Math.Clamp(a, 1, Math.Max(1, total));
        b = Math.Clamp(b, a, Math.Max(1, total));
        return (a, b);
    }

    // Seeding the whole file gives the Coder every line number to edit from.
    private const int WHOLE_FILE_SEED_LINES = 200;
    private const int SEED_PAD = 8;

    private static string ReadNumberedView(string root, string file, List<CodeStep> steps)
    {
        string abs;
        try { abs = Path.GetFullPath(Path.Combine(root, file)); }
        catch { return ""; }
        // A new file has nothing to seed.
        if (!File.Exists(abs))
            return "";
        string[] lines;
        try { lines = File.ReadAllLines(abs); }
        catch { return ""; }
        int total = lines.Length;
        if (total == 0)
            return "";

        List<(int Start, int End)> windows = new();
        if (total <= WHOLE_FILE_SEED_LINES)
        {
            windows.Add((1, total));
        }
        else
        {
            List<(int Start, int End)> ranges = new();
            foreach (CodeStep s in steps)
            {
                (int Start, int End)? r = ParseRange(s.Range, total);
                // A large file with an unlocated step is left for the Coder to read.
                if (r is null)
                    return "";
                ranges.Add((Math.Max(1, r.Value.Start - SEED_PAD), Math.Min(total, r.Value.End + SEED_PAD)));
            }
            if (ranges.Count == 0)
                return "";
            ranges.Sort((x, y) => x.Start.CompareTo(y.Start));
            foreach ((int s, int e) in ranges)
            {
                if (windows.Count > 0 && s <= windows[^1].End + 2)
                    windows[^1] = (windows[^1].Start, Math.Max(windows[^1].End, e));
                else
                    windows.Add((s, e));
            }
        }

        StringBuilder sb = new();
        for (int w = 0; w < windows.Count; w++)
        {
            (int s, int e) = windows[w];
            if (windows.Count > 1)
                sb.AppendLine($"… (lines {s}–{e}) …");
            for (int i = s; i <= e; i++)
                sb.AppendLine($"{i,6}: {lines[i - 1]}");
        }
        return sb.ToString().TrimEnd();
    }


    private static string? NearestProject(string absFile, string root)
    {
        string rootFull;
        try { rootFull = Path.GetFullPath(root); } catch { return null; }
        string? dir = Path.GetDirectoryName(absFile);
        while (dir is not null && dir.StartsWith(rootFull, StringComparison.Ordinal))
        {
            string[] projs;
            try { projs = Directory.GetFiles(dir, "*.csproj"); } catch { return null; }
            if (projs.Length > 0)
                return projs[0];
            if (string.Equals(dir, rootFull, StringComparison.Ordinal))
                break;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    private static async Task<(bool Ran, string Output)> DotnetBuild(string csproj, CancellationToken ct)
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName               = ProcessRunner.Find("dotnet"),
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                WorkingDirectory       = Path.GetDirectoryName(csproj) ?? "."
            };
            if (Path.IsPathRooted(psi.FileName))
                psi.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(psi.FileName);
            psi.ArgumentList.Add("build");
            psi.ArgumentList.Add(csproj);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("Debug");
            psi.ArgumentList.Add("--nologo");
            psi.ArgumentList.Add("-clp:ErrorsOnly");
            // Lets Windows-targeted projects get far enough to surface real errors.
            psi.ArgumentList.Add("-p:EnableWindowsTargeting=true");

            using Process proc = new() { StartInfo = psi };
            StringBuilder buf = new();
            proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (buf) buf.AppendLine(e.Data); };
            proc.ErrorDataReceived  += (_, e) => { if (e.Data is not null) lock (buf) buf.AppendLine(e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(180));
            try { await proc.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { /* ignore */ }
                if (ct.IsCancellationRequested)
                    throw;
                return (false, "build timed out");
            }
            lock (buf)
                return (true, buf.ToString());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (false, $"build could not run: {ex.Message}"); }
    }

    private static Dictionary<string, List<string>> CollectCsErrors(string output, string root)
    {
        Dictionary<string, List<string>> byFile = new(StringComparer.OrdinalIgnoreCase);
        string rootFull;
        try { rootFull = Path.GetFullPath(root); } catch { rootFull = root; }
        foreach (Match m in Regex.Matches(output,
                     @"(?im)^(?<path>[^(\r\n]+\.cs)\((?<line>\d+),\d+\):\s*error\s+(?<code>CS\d+):\s*(?<msg>.*?)(?:\s*\[[^\]]*\])?$"))
        {
            string path = m.Groups["path"].Value.Trim();
            string rel  = path;
            try
            {
                string full = Path.GetFullPath(path);
                if (full.StartsWith(rootFull, StringComparison.Ordinal))
                    rel = Path.GetRelativePath(rootFull, full);
            }
            catch { /* keep raw path */ }
            string line = $"line {m.Groups["line"].Value}: error {m.Groups["code"].Value}: {m.Groups["msg"].Value.Trim()}";
            if (!byFile.TryGetValue(rel, out List<string>? list))
                byFile[rel] = list = new();
            if (!list.Contains(line))
                list.Add(line);
        }
        return byFile;
    }
    /// ##########################
}
