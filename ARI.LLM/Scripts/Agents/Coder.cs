using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

/// <summary>Per-CodePhase prompt + sampling override for the coding pipeline (deserialised from the
/// Coder entry in Agents.json). A null sampling member falls back to the flat agent default,
/// then the server baseline.</summary>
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

/// <summary>
/// The coding agent: runs ON the main thread with exploration tools (read/search) and its own edit tools
/// (edit_file/write_file/…) plus build_project to verify. It infers whether a request needs a plan
/// (refactor / cross-file → present a plain-English plan and wait for approval) or can just be done
/// (a rename → execute directly), then drives its own tool loop: edit, build, fix its own compile errors,
/// and summarise. The LLM side is its SystemPrompt + per-phase prompts; the C# side is <see cref="RunLoop"/>.
/// </summary>
internal sealed class Coder : Agent
{
    public Coder() { }

    // Coding prompts are verbose and already logged by the pipeline; don't double-log them.
    internal override bool SuppressLog => true;

    /// ##########################
    ///     Per-thread code context
    /// ##########################
    // The client sends the project map, the coding-conventions rulebook and any project rules when it
    // connects a project; they are appended to this agent's system prompt for that thread.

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

    /// <summary>Makes sure this thread's system prompt carries the user's current coding conventions. They used to
    /// arrive only with the desktop client's file-tree message, so a thread where that never came (or came without
    /// them) coded with no conventions at all. Now the server's own copy is applied on every turn; the prompt only
    /// changes — and re-prefills once — when the conventions file itself was edited.</summary>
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
        // Coding conventions are NOT here: they ride in the mode block (ModePromptFor), the last thing the model
        // reads before it writes code, instead of sitting buried under the persona in the system prompt.
        Block("## Project rules",      s.ProjectRules);
        Block("## Project map",        s.ProjectMap);
        return sb.ToString();
    }

    internal override string PersistentContext(Thread thread) => BuildStaticContext(GetOrCreateState(thread.Key)) + ProjectInstructions(thread);

    // A project's own instruction file, the way coding agents read CLAUDE.md or AGENTS.md: the first of these at the project's root is
    // given to the Coder on every turn. Read again only when the file changes, so it costs nothing until it's edited.
    private static readonly string[] instructionFiles = ["ARI.md", "AGENTS.md", "CLAUDE.md"];
    private const int MAX_INSTRUCTION_CHARS = 8000;
    private readonly ConcurrentDictionary<string, (DateTime Written, string Block)> instructionCache = new();

    private string ProjectInstructions(Thread thread)
    {
        if (thread is not { FilesystemRoot: { Length: > 0 } root, IsRemoteProject: false }) return "";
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

    // #112: during long exploration the agent goes minutes emitting only tool calls. Every ~90s of
    // tool-only work, force a one-sentence check-in — better UX and it re-anchors purpose against the
    // "search because my history is all searches" momentum that drives over-exploration.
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
    // SystemPrompt (base field) holds the INVARIANT [Role] text; each phase supplies its own [Mode] prompt
    // and sampling. Planning = warm/exploratory, Development = cold/precise. Configured in Agents.json.
    [JsonPropertyName("phases")] public Dictionary<string, PhaseConfig>? Phases { get; init; }

    private PhaseConfig? PhaseFor(Thread t)
        => Phases is not null && Phases.TryGetValue(t.Phase.ToString(), out PhaseConfig? p) ? p : null;

    // The mode instructions go in the trailing system message (modeNudge) rather than the base system
    // prompt so they arrive as a clearly-labelled second [SYSTEM] block the LLM can distinguish from the
    // stable role/persona context. Returns null when there is no phase config (flat mode).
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


    // Phase enforcement. Runs before EVERY tool call on this thread (local ServerFileSystem tools AND the
    // client's forwarded edit/write tools), so "no building in Planning" holds on both paths uniformly.
    private sealed class CoderTurnState : ToolTurnState { public int Changes; }
    internal override ToolTurnState NewTurnState() => new CoderTurnState();

    /// <summary>After this many file changes in one turn she must stop and check in with the user. 0 turns it off. Read from Code.json.</summary>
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

    internal override string? OnToolCall(Thread thread, ToolTurnState state, string toolName, string callId, string argsJson)
    {
        // A pair programmer doesn't disappear into a long run of changes: after a handful, stop and talk it over.
        if (state is CoderTurnState cs && toolName is "edit_file" or "edit_files" or "write_file" or "delete_file" or "move_file"
            && CheckInEdits() is int limit and > 0 && cs.Changes >= limit)
            return $"[System: you have made {cs.Changes} file changes this turn. Stop making changes now. Tell the user in a few plain sentences what you have done so far, what is left, and anything you were unsure about, then ask whether to carry on. Do not call any more edit tools this turn.]";

        // Safe mode: a pure edit-block overlay, independent of the plan/build phase. She may reason, explore,
        // and even call start_build, but any file-mutating tool bounces until the user disables safe mode
        // (which clears automatically when they approve a plan). This is NOT planning mode.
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

    // Track files this agent edits, so build_project knows what to build. Runs after every tool on both
    // the local and remote paths.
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
                        if (f.TryGetProperty("path", out JsonElement fp) && fp.GetString() is { Length: > 0 } each) thread.TouchedFiles.Add(each.Trim());
                }
                catch { }
            }
            string? path = ToolCallParser.TryExtractJsonString(argsJson, "path");
            if (!string.IsNullOrWhiteSpace(path))
                thread.TouchedFiles.Add(path.Trim());
        }
        if (state is CoderTurnState cs && toolName is "edit_file" or "edit_files" or "write_file" or "delete_file" or "move_file"
            && !ToolCallParser.IsError(result) && !result.StartsWith("[System:", StringComparison.Ordinal))
            cs.Changes++;
        return result;
    }


    private sealed record CodePlan(List<string> Decisions, List<CodeStep> Steps);
    private sealed record CodeStep(string File, string Range, string Change);

    // Entry for every user turn on a Code thread (from CodePipeline). Registers the phase tools and runs the
    // architect turn(s): a dev_mode / planning_mode hand-off auto-continues into the new mode within the same
    // call. The plan prose lives in History — nothing is stashed; the phase (Thread.Phase) is the only state.
    internal async Task<string> RunLoop(
        Thread parent, string threadKey, string prompt, string username,
        string? root, FileSnapshots snapshots, CancellationTokenSource cts, Func<string, Task>? onDelta,
        bool remote = false, string? recallNotes = null, double? recallSeconds = null, string? contextSummary = null)
    {
        // The architect is a conversational coding agent driving its OWN tool loop: exploration (read-only) plus
        // two execution tools — spawn_coder (dispatch one edit) and build_project (verify). It infers whether a
        // request needs a plan (refactor/cross-file → present + wait) or can just be done (rename → execute).
        // Remote projects: the client's forwarded read/preview/list/search/find tools are ALREADY on `parent`
        // (they run on the client's machine) — reuse them. Local projects: bind ServerFileSystem to this disk.
        //
        // Bind this turn's project context onto the thread. ToolFactories (global, agent-agnostic) reads
        // this to construct filesystem_tools/coding_tools for request_tools — there is no per-agent
        // allowlist; a group resolves for whichever thread actually has a project bound. Remote: the client's
        // forwarded tools cover the files, but a server-side binding already on the thread (the project's
        // server path, or bind_project) is kept when this server can reach that folder — wiping it every
        // turn left git and other server-side tools permanently "unbound" on a desktop chat whose project
        // lives on this machine. An unreachable folder (a genuinely remote machine) is still cleared.
        parent.FilesystemRoot     = remote
            ? (parent.FilesystemRoot is { } bound && Directory.Exists(bound) ? bound : null)
            : root;
        // Always a real ledger, remote or not: server file tools can still be on a remote thread (a kept
        // server-side binding, request_tools), and a null ledger makes edit_file refuse every file.
        parent.Snapshots       = snapshots;
        parent.IsRemoteProject = remote;
        parent.Ct              = cts.Token;

        // filesystem_tools and coding_tools (ToolGroups.json) are catalogued groups, but BOTH are hot for this
        // agent — filesystem tools fire almost every turn, and build_project is called on nearly every
        // Development turn ("edit, then build to verify" below) — so #126's deferral saving doesn't apply
        // here (a request_tools round-trip on most turns costs more than the schema tokens it'd save).
        // PreloadedTools in Agents.json defaults both groups to eager for exactly that reason; nothing stops
        // this agent (or any other) from calling request_tools for them explicitly too — preloading just
        // means it doesn't have to.
        // root is null when no project is bound and the client sent no path — no ServerFileSystem,
        // no filesystem_tools/coding_tools (ToolFactories resolves both off FilesystemRoot, which is
        // null here). The architect still runs: a request that only needs what's already in the
        // conversation (an attachment, pasted code) doesn't need a project at all.
        if (!remote && root is not null)
        {
            if (PreloadedTools?.Contains("filesystem_tools", StringComparer.OrdinalIgnoreCase) == true)
                ToolFactories.LoadGroup("filesystem_tools", parent);
            if (PreloadedTools?.Contains("coding_tools", StringComparer.OrdinalIgnoreCase) == true)
                ToolFactories.LoadGroup("coding_tools", parent);
        }
        // Project tools don't need a bound root (they are how one gets bound). Loading them up front keeps the tool list
        // the same for the whole turn: a group fetched mid-turn changes the tool block at the top of the prompt, and the
        // server then has to read the whole conversation in again (on the Studio's Deep server, ~100 s at 20k tokens).
        if (PreloadedTools?.Contains("project_tools", StringComparer.OrdinalIgnoreCase) == true)
            ToolFactories.LoadGroup("project_tools", parent);

        // Files edited this turn — the build-error owner tag + "did anything change". Populated by the edit
        // tools via AfterTool (works for both the local wrappers and the client's forwarded edit tools).
        parent.TouchedFiles.Clear();

        // Deterministic edit freeze: when the user forbids changes this turn ("planning only") — enforced at the
        // tool layer by BeforeTool alongside the Planning-mode edit block.
        bool editsForbidden = UserForbadeEdits(prompt);

        // Remote: build_project isn't behind the group system above (its factory skips remote projects even
        // when a server-side root is kept — see comment above) — the client's forwarded tools already put its equivalents on
        // `parent`, so this is registered directly the same way, outside ToolFactories.
        if (remote)
            parent.RegisterTool("build_project", BuildProjectSchema,
                async _ => await BuildRemote(parent, parent.TouchedFiles, cts.Token),
                displayFormatter: _ => "<!--ari-tool-start:build_project:project-->");

        bool bypass = Environment.GetEnvironmentVariable("ARI_GATE_BYPASS") == "1";
    /// ##########################


        /// ##########################
        ///     State transitions (system-driven, not LLM-driven)
        /// ##########################
        // plan_proposed(payload): the architect calls this the moment its plan is written — while its reads
        // are STILL resident, so the payload is complete. It marks a plan-on-the-table and force-ends the turn.
        // The user then approves (→ CodePipeline moves to Development next turn WITH the payload) or gives
        // feedback (→ stays Planning to revise). In an automated run there's no user, so it self-approves.
        parent.RegisterTool("plan_proposed", planProposedSchema, argsJson =>
        {
            parent.HandoffPayload = ToolCallParser.TryExtractJsonString(argsJson, "payload");
            if (bypass)
            {
                parent.Phase = CodePhase.Development;
                return Task.FromResult<ToolResult>("[System: plan captured — automated run, building now.]");
            }
            parent.PlanProposed = true;
            parent.EndTurnNow   = true;   // clean boundary — nothing else runs this turn
            return Task.FromResult<ToolResult>("[System: plan proposed and captured. STOP now — the user will approve it (then you build) or ask for changes (then you revise). Do not build yet.]");
        });
        // start_build(): the model judged the task simple enough to implement directly — flip to Development
        // NOW, within this same turn, so its edit tools unlock and it just does it (no plan, no approval).
        // Unlike plan_proposed it does NOT end the turn. Safe mode still blocks the actual edits (orthogonal).
        parent.RegisterTool("start_build", startBuildSchema, _ =>
        {
            parent.Phase = CodePhase.Development;
            return Task.FromResult<ToolResult>("[System: building now — implement the change directly, then build to verify. " +
                                   "If it turns out bigger than expected, call replan and propose a plan instead.]");
        });
        // replan(reason): from Development, hand back to Planning when the plan turns out wrong/blocked.
        parent.RegisterTool("replan", replanSchema, argsJson =>
        {
            parent.Phase        = CodePhase.Planning;
            parent.PlanProposed = false;
            parent.EndTurnNow   = true;
            string reason = ToolCallParser.TryExtractJsonString(argsJson, "reason") ?? "";
            return Task.FromResult<ToolResult>($"[System: the plan needs revising — back in planning. Tell the user what you found: {reason}]");
        });

        // Per-turn nudge. The [Mode] system prompt carries the behaviour; this is a short reminder of THIS turn.
        string nudge = parent.Phase == CodePhase.Planning
            ? (bypass
                ? "PLANNING (automated run). Explore leanly, then call plan_proposed with a complete payload — it auto-approves and builds."
                : parent.RevisingPlan
                    // Amend turn: the [Task] above is the user's requested change to a plan you already proposed.
                    // The model's failure mode is writing the revised plan as a PROSE section and never calling
                    // plan_proposed — so forbid prose outright and demand the tool call be the ONLY output.
                    ? "PLANNING — REVISION. The user did not approve your last plan; [Task] is the change they want. Proceed EXACTLY:\n1. Reuse what you already know (read a file ONLY if the change needs a detail you genuinely lack).\n2. Do NOT write the plan, or any part of it, as prose in your message.\n3. Emit ONE plan_proposed tool call whose payload is the FULL revised plan — and output NOTHING ELSE this turn. No lead-in sentence, no prose, no explanation: the tool call is your entire reply. Do NOT build."
                    : "PLANNING. If the request is genuinely vague, ask ONE clarifying question and stop. Otherwise You are the user's pair programmer, so JUDGE the task: call start_build and implement directly ONLY when the user told you exactly what to change and it touches one or two files; if you would be choosing the approach, the files or what to include, say in two or three sentences what you would do and ask, or explore with read tools then PROPOSE — and a proposal is ONE plan_proposed call and NOTHING ELSE (no prose, no lead-in sentence): the full plan is its payload. NEVER write the plan, or any step of it, as prose in your message — prose is not a proposal and leaves the user nothing to approve. At any moment you are doing exactly one of: exploring (read tools), building directly (start_build), or proposing (plan_proposed). Don't over-read.")
            : "DEVELOPMENT. Build the plan from the [Handoff] payload above — edit one file at a time, then build to verify. If the plan is genuinely wrong, call replan.";
        if (editsForbidden)
            nudge += " [The user has forbidden edits this turn — do not build; plan only.]";

        // Development turns carry the architect's handoff payload (the working set — reads don't persist).
        string handoff = parent.Phase == CodePhase.Development && !string.IsNullOrWhiteSpace(parent.HandoffPayload)
            ? $"[Handoff — a plan summary, not the code. Build it now: create the NEW files with write_file; for each EXISTING file, preview_file it once then edit. Never preview a NEW file — it does not exist yet.]\n{parent.HandoffPayload}\n\n"
            : "";
        string? modePrompt = ModePromptFor(parent);
        string modeNudge   = modePrompt is not null ? $"{modePrompt}\n\n{nudge}" : nudge;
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
        });

        // Deterministic safety net for the amend path (NOT a content heuristic). A revision turn is ALWAYS a
        // proposal: the user already stated the change, so the model never needs to ask a question here — its
        // reply can only be the revised plan. Strong steering (the strict revision nudge) makes it call
        // plan_proposed ~88% of the time; for the rest it writes the plan as prose. Since we KNOW this turn is a
        // proposal (because RevisingPlan is set — no guessing about what the text is), promote that prose to a
        // proposal so the user always gets the chip + Accept/Amend buttons.
        if (parent.RevisingPlan && !parent.PlanProposed)
        {
            Shared.Logger.LogInformation("[Coder] ({Thread}) revision turn ended without plan_proposed — promoting reply to a proposal.", parent.Key);
            parent.HandoffPayload = response;
            parent.PlanProposed   = true;
            if (!response.Contains("<!--ari-plan-proposed-->", StringComparison.Ordinal))
                response += "\n\n<!--ari-plan-proposed-->";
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
                          "This ENDS your turn — do not build. CRITICAL: your file reads/previews do NOT survive into the " +
                          "build stage, so the 'payload' you pass here becomes the build's ENTIRE working context. Call it " +
                          "now, while you still have everything in front of you — make the payload self-contained.",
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

    /// <summary>True when the user's message explicitly forbids making changes this turn ("planning only",
    /// "do not edit any files", "don't make changes without my permission"). Deliberately conservative:
    /// only unambiguous no-edit phrasings trigger the freeze — a false positive just means a plan-only turn.</summary>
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

    /// <summary>Runs ONE Coder on its OWN sub-thread for a single edit. The Coder streams into that child thread
    /// (its edit cards + result live in the child's history); the architect's response only holds a
    /// <see cref="Subthread"/> anchor pointing at the child, so the child renders inline for display yet never
    /// enters the architect's context. Returns the lean result summary and whether the target file actually
    /// changed (the success signal the architect gates on).</summary>

    // Strips UI display artefacts out of a Coder's prose before it enters the architect's context: the child's
    // stream text embeds tool-use cards (<div class="tool-use">…</div>) and marker comments (<!--ari-…-->)
    // which are display-only noise to another model.
    private static string CleanCoderProse(string prose)
    {
        prose = Regex.Replace(prose, "<div class=\"tool-use\">.*?</div>", "", RegexOptions.Singleline);
        prose = Regex.Replace(prose, "<!--ari-.*?-->", "", RegexOptions.Singleline);
        return prose.Trim();
    }

    /// <summary>True when the child's trace shows its final mutating attempt (edit/write/revert) was blocked or
    /// errored — i.e. an edit landed earlier but the Coder was subsequently refused mid-repair. That pattern means
    /// the file's state is unverified and possibly broken, whatever the Coder's summary says.</summary>
    private static bool ChildEditTrouble(Thread child)
    {
        bool lastMutatingFailed = false;
        foreach (Response r in child.History.OfType<Response>())
            foreach (TraceStep s in r.Trace ?? Enumerable.Empty<TraceStep>())
            {
                if (s.Kind != "tool_result" || s.Name is not ("edit_file" or "edit_files" or "write_file" or "revert_file" or "move_file" or "delete_file"))
                    continue;
                string t = (s.Text ?? "").TrimStart();
                lastMutatingFailed = t.StartsWith("[Blocked") || t.StartsWith("[Error") || t.StartsWith("[System") || t.StartsWith("Error");
            }
        return lastMutatingFailed;
    }

    // The forwarded client tools a remote Coder needs, run_command included so its commands run on the client.
    // Preferred path: the client
    // WebSocket layer's cloner, which registers a FRESH
    // guardrail scope for the child (its own read-dedup/preview/dirty state — a sub-agent must never inherit the
    // parent's "already read" ledger, since its context starts empty). Fallback: copy the parent's delegates
    // (shared state — pre-cloner behaviour) so a Coder still works if the cloner isn't wired.
    private static void CopyForwardedCoderTools(Thread from, Thread to)
    {
        if (from.ClientToolCloner is not null && from.ClientToolCloner(to))
            return;
        foreach (string name in new[] { "preview_file", "read_file", "search_files", "find_files", "list_directory", "run_command", "edit_file", "write_file", "delete_file", "move_file", "revert_file" })
            if (from.tools.TryGetValue(name, out (object Schema, Func<string, Task<ToolResult>> Execute, Func<string, string>? Display, Func<string, string>? DisplayAfter, Func<string, string?>? StreamingDisplay, Func<string, string?>? StreamingPreCheck, Func<string, string?>? PreCheck, Func<string, ToolResult, ToolResult>? PostRun) t))
                to.tools[name] = t;
    }

    // True if the child issued a successful mutating tool call (its result isn't an error/refusal marker).
    private static bool ChildLandedEdit(Thread child)
    {
        foreach (Response r in child.History.OfType<Response>())
            foreach (TraceStep s in r.Trace ?? Enumerable.Empty<TraceStep>())
            {
                if (s.Kind != "tool_result" || s.Name is not ("edit_file" or "edit_files" or "write_file" or "move_file" or "delete_file"))
                    continue;
                string t = (s.Text ?? "").TrimStart();
                if (!t.StartsWith("[Error") && !t.StartsWith("[System") && !t.StartsWith("SAFETY MODE") && !t.StartsWith("Error"))
                    return true;
            }
        return false;
    }

    /// <summary>Builds the project(s) containing the touched files; groups CS errors by file and tags each file
    /// as one the architect edited (fix it) or pre-existing (leave it, mention in the summary).</summary>
    internal static async Task<string> BuildTouched(HashSet<string> touched, string root, CancellationToken ct)
    {
        if (touched.Count == 0)
            return "[System: no files have been changed yet — make your edits first.]";
        // TouchedFiles holds project-relative paths (from the edit tool args); resolve to absolute for the
        // NearestProject lookup and the yours-vs-pre-existing tagging below.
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
                foreach (string e in kv.Value) if (!l.Contains(e)) l.Add(e);
            }
        }
        if (!anyRan)           return "[System: the project could not be built on this machine — skip the build and write your summary.]";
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
            foreach (string e in errs) sb.AppendLine($"  - {e}");
        }
        sb.Append(anyYours
            ? "\nFix the errors in the file(s) YOU edited by spawning coders, then call build_project again."
            : "\nEvery error is in a file you did NOT touch — these are pre-existing (common in a large refactor). Do NOT try to fix them; go straight to your summary and state that these pre-existing build errors remain.");
        return sb.ToString();
    }

    /// <summary>Remote build: there's no dotnet on this server for the client's project, so run `dotnet build` on
    /// the CLIENT via its forwarded run_command and hand the raw output back to the architect. (The yours-vs-
    /// pre-existing tagging that BuildTouched does needs local disk; on remote we return the client's output as-is.)</summary>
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
        // The Coder's file tools are loaded up front (locate, preview, read, edit, recover); everything else is
        // reachable through request_tools, like any thread. preview_file satisfies the preview-before-read gate.
        ServerFileSystem fs = new(root, ct, snapshots);
        new PreviewFile(fs).Register(child);
        new Read(fs).Register(child);
        new SearchFiles(fs).Register(child);
        new FindFiles(fs).Register(child);
        new EditFile(fs).Register(child);
        new EditFiles(fs).Register(child);
        new WriteFile(fs).Register(child);
        new RevertFile(root, ct, snapshots).Register(child);   // RevertFile is snapshot-tied — not via FileSystem yet
        new DeleteFile(fs).Register(child);
        new MoveFile(fs).Register(child);
        new ListDirectory(fs).Register(child);
        // Every other tool is one request away, as on any thread: no pipeline gets a fixed list.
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

    // Files at/under this many lines are seeded whole (gives the Coder every line number to edit from). Larger
    // files are seeded as windows around the step ranges; if any step lacks a range, the seed is skipped and
    // the Coder reads the file itself (so it never edits a large file blind).
    private const int WHOLE_FILE_SEED_LINES = 200;
    private const int SEED_PAD = 8;

    /// <summary>Builds a line-numbered view of <paramref name="file"/> to seed a Coder with the located
    /// content. Whole file when small; merged windows around the step ranges when large; empty string when a
    /// large file has a step with no usable range (caller then lets the Coder read it).</summary>
    private static string ReadNumberedView(string root, string file, List<CodeStep> steps)
    {
        string abs;
        try { abs = Path.GetFullPath(Path.Combine(root, file)); }
        catch { return ""; }
        // new file (write) — nothing to seed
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
                // large file + unlocated step → let the Coder read it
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
                else windows.Add((s, e));
            }
        }

        StringBuilder sb = new();
        for (int w = 0; w < windows.Count; w++)
        {
            (int s, int e) = windows[w];
            if (windows.Count > 1) sb.AppendLine($"… (lines {s}–{e}) …");
            for (int i = s; i <= e; i++) sb.AppendLine($"{i,6}: {lines[i - 1]}");
        }
        return sb.ToString().TrimEnd();
    }


    /// <summary>Nearest .csproj walking up from a file, bounded by the project root.</summary>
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
                FileName               = "dotnet",
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                WorkingDirectory       = Path.GetDirectoryName(csproj) ?? "."
            };
            psi.ArgumentList.Add("build");
            psi.ArgumentList.Add(csproj);
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("Debug");
            psi.ArgumentList.Add("--nologo");
            psi.ArgumentList.Add("-clp:ErrorsOnly");
            // Harmless for cross-platform projects; lets Windows-targeted ones get far enough to surface real
            // C# errors on macOS/Linux instead of failing immediately on the framework reference.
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
            lock (buf) return (true, buf.ToString());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (false, $"build could not run: {ex.Message}"); }
    }

    /// <summary>Pulls C# compile errors (CS####) out of dotnet build output, keyed by file path relative to
    /// the project root. Ignores NETSDK/MSB/XAML/framework errors so an unbuildable-on-this-OS project (WPF)
    /// doesn't masquerade as a code error.</summary>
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
