using System.Collections.Concurrent;
using System.Diagnostics;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal sealed class CodePipeline : Pipeline
{
    private readonly Coder? coder;
    private readonly Memory? memory;
    private readonly Context? context;
    private readonly Engram? engram;

    protected override Agent PrimaryAgent => coder!;
    protected override string PipelineName => "Code";

    internal CodePipeline(
        Coder?   coder,
        Memory?  memory,
        Context? context,
        Engram?  engram,
        ConcurrentDictionary<string, CancellationTokenSource> processingThreads,
        ConcurrentDictionary<string, LiveCallInfo>             liveCalls,
        Action<string>                                          notifyWatchers)
        : base(processingThreads, liveCalls, notifyWatchers)
    {
        this.coder   = coder;
        this.memory  = memory;
        this.context = context;
        this.engram  = engram;
    }

    protected override LiveCallInfo BuildLiveCall(string threadKey) =>
        new("Code", threadKey, 0, coder?.BudgetResponse ?? 0, coder?.BudgetContext ?? 0, 0);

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

        Shared.Logger.LogInformation("[Code] ({Thread}) prompt\n\"{Prompt}\"", threadKey, effectivePrompt);

        bool spoken = onTextDelta is not null;
        if (spoken && thread.PlanProposed && IsSpokenYes(VoiceNotes.Strip(effectivePrompt)))
            effectivePrompt = "[approve-plan]";

        string? contextSummary = context?.GetContext(threadKey);
        string? recallBlock    = null;
        double? recallSeconds  = null;
        if (memory is not null && thread.HasMemoryAccess && !(thread.PlanProposed && effectivePrompt.Trim() == "[approve-plan]"))
        {
            PrivacyMode privacyMode = thread.IsGuarded ? PrivacyMode.Guarded : PrivacyMode.Unrestricted;
            Stopwatch recallSw = Stopwatch.StartNew();
            try
            {
                List<ThreadMessage> chatHistory = thread.GetChatHistory();
                recallBlock = await memory.GetNotes(chatHistory, effectivePrompt, contextSummary, cts.Token, privacyMode);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A failed recall must never block coding.
                Shared.Logger.LogWarning(ex, "[Memory] ({Thread}) Memory recall failed on a code thread — continuing without memories. {Error}", threadKey, ex.Message);
            }
            recallSeconds = recallSw.Elapsed.TotalSeconds;
        }

        thread.TurnSerial++;

        // Driven by the user's verdict, not the model's.
        bool approve = thread.PlanProposed && effectivePrompt.Trim() == "[approve-plan]";
        thread.RevisingPlan = thread.PlanProposed && !approve;
        if (thread.PlanProposed)
        {
            thread.Phase        = approve ? CodePhase.Development : CodePhase.Planning;
            thread.PlanProposed = false;
            if (approve)
                effectivePrompt = "Approved — build the plan from your payload now.";
            // Approving a plan is the user saying go, and building it may mean handing parts to workers and committing.
            if (approve)
            {
                thread.SafeMode = false;
                thread.PlanApproved = true;
                foreach (string tool in buildTools)
                    ToolFactories.LoadWithGroup(tool, thread);
            }
        }
        // A message in the middle of a build ("carry on", "why did you stop?") doesn't cancel the approved plan.
        else if (!(thread.Phase == CodePhase.Development && Todo.Unfinished(threadKey)))
            thread.Phase = CodePhase.Planning;

        bool remote = thread.HasClientTools;

        // No disk fallback ever: it would edit the server's files.
        string? resolvedRoot = remote
            ? (localPath ?? "")
            : LocalRoot(localPath, thread.FilesystemRoot);
        FileSnapshots snapshots = new();

        if (coder is null)
            throw new InvalidOperationException("Coder is not configured — the code pipeline cannot run.");

        coder.RefreshConventions(threadKey, LLMModule.ConventionsProvider?.Invoke());

        HashSet<string> touchedBefore = new(thread.TouchedFiles, StringComparer.OrdinalIgnoreCase);
        string report = await coder.RunLoop(thread, threadKey, effectivePrompt, username, resolvedRoot, snapshots, cts, onDelta, remote,
            recallBlock, recallSeconds, contextSummary, onTextDelta);

        // The plan is only on screen, and silence would sound like nothing happened.
        if (spoken && thread.PlanProposed)
            await onTextDelta!("The plan is on your screen. Say go ahead and I'll build it, or tell me what to change.");

        if (thread.TouchedFiles.Any(f => !touchedBefore.Contains(f)))
        {
            try
            {
                await CodeReview.Run(thread, effectivePrompt, report, remote ? null : resolvedRoot, () => thread.TouchedFiles.Where(f => !touchedBefore.Contains(f)).ToList(),
                    again => coder.RunLoop(thread, threadKey, again, username, resolvedRoot, snapshots, cts, onDelta, remote, null, null, contextSummary, onTextDelta),
                    name => LLMModule.CustomAgentByName?.Invoke(name), cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { throw; }
            catch (Exception ex) { Shared.Logger.LogWarning("[CodeReview] ({Thread}) review failed: {Err}", threadKey, ex.Message); }
        }
        return report;
    }

    private static readonly string[] buildTools = ["git", "browser", "spawn_agent", "wait_for_agent", "merge_agent_work"];

    // "Yes, go ahead" said out loud does what the Accept button does. Anything longer, or with a "but", is a change to the plan.
    private const int SPOKEN_YES_MAX_WORDS = 8;
    private static readonly System.Text.RegularExpressions.Regex spokenYes = new(
        @"^\W*(\w+\W+)?(yes|yeah|yep|yup|sure|okay|ok|go ahead|go for it|do it|build it|approved?|accept(ed)?|sounds good|looks good|that's (fine|good|great))\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex spokenChange = new(@"\b(but|don't|do not|not|no|wait|except|instead|change|without|stop|only|first)\b|\?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    internal static bool IsSpokenYes(string said) =>
        said.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= SPOKEN_YES_MAX_WORDS && spokenYes.IsMatch(said) && !spokenChange.IsMatch(said);

    private static string? LocalRoot(string? localPath, string? boundRoot)
    {
        if (!string.IsNullOrWhiteSpace(localPath) && Directory.Exists(localPath))
            return Path.GetFullPath(localPath);
        return boundRoot is { } bound && Directory.Exists(bound) ? bound : null;
    }
}
