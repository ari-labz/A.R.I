using System.Collections.Concurrent;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal sealed class DreamPipeline : Pipeline
{
    private readonly Dreamer dreamer;
    // Content, context and title to a new thread key.
    private readonly Func<string, string, string, string> onWake;

    protected override Agent PrimaryAgent => dreamer;
    protected override string PipelineName => "Dream";

    internal DreamPipeline(
        Dreamer                                                dreamer,
        Func<string, string, string, string>                   onWake,
        ConcurrentDictionary<string, CancellationTokenSource> processingThreads,
        ConcurrentDictionary<string, LiveCallInfo>             liveCalls,
        Action<string>                                          notifyWatchers)
        : base(processingThreads, liveCalls, notifyWatchers)
    {
        this.dreamer = dreamer;
        this.onWake  = onWake;
    }

    protected override LiveCallInfo BuildLiveCall(string threadKey) =>
        new("Dream", threadKey, 0, dreamer.BudgetResponse, dreamer.BudgetContext, 0);

    protected override async Task<string> RunAsync(
        Thread                  thread,
        string                  threadKey,
        string                  effectivePrompt,
        string                  username,
        string?                 platformContext,
        Func<string, Task>?     onDelta,
        CancellationTokenSource cts,
        string?                 localPath,
        Func<string, Task>?     onTextDelta = null)
    {
        RegisterDreamTools(thread);

        Shared.Logger.LogInformation("[Dream] ({Thread}) starting dream turn.", threadKey);

        // A system nudge so ARI treats it as her own frame.
        string result = await dreamer.Prompt(thread, "", new PromptOptions
        {
            Ct        = cts.Token,
            OnDelta   = onDelta,
            ModeNudge = platformContext,
        });

        if (dreamer.WakeRequest is { Kind: ToolResult.ContentKind.Wake } wake)
        {
            if (wake.SendAt is { } at && at > DateTime.Now)
            {
                Shared.Logger.LogInformation("[Dream] ({Thread}) Wake decided — holding it until {At:HH:mm}.", threadKey, at);
                HeldWake.Hold(new HeldWake(wake.Text, wake.Context, wake.Title, wake.Topic, at));
            }
            else
            {
                Shared.Logger.LogInformation("[Dream] ({Thread}) Wake called — opening proactive thread.", threadKey);
                Send(wake.Text, wake.Context, wake.Title, wake.Topic);
            }
        }

        return result;
    }

    internal bool SendHeldWake(bool now)
    {
        if (HeldWake.Current is not { } held || (!now && held.SendAt > DateTime.Now))
            return false;
        if (HeldWake.Take() is not { } taken)
            return false;
        Shared.Logger.LogInformation("[Dream] Sending the wake message held until {At:HH:mm}.", taken.SendAt);
        Send(taken.Content, taken.Context, taken.Title, taken.Topic);
        return true;
    }

    private void Send(string content, string context, string title, string topic)
    {
        onWake(content, context, title);
        WakeHistory.Record(topic, title);
    }

    // Dreams are read-only.
    private static readonly HashSet<string> dreamExcluded =
        ["edit_memory",
         // Reading how tools are written only leads to the owner-only authoring tools.
         "tool_docs", "read_tool", "list_my_tools"];

    internal static void RegisterDreamTools(Thread thread)
    {
        foreach (string name in ToolFactories.AllNames())
            if (!dreamExcluded.Contains(name) &&
                ToolFactories.TryBuild(name, thread, out Tool tool) && tool.Access == ToolAccess.Read)
                tool.Register(thread);

        new Wake().Register(thread);
        new Sleep().Register(thread);
        new SaveQuestion().Register(thread);
    }
}
