using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal sealed class DreamOrchestrator : IDisposable
{
    // Wait this long after the last activity before dreaming.
    private const int IDLE_GRACE_SECONDS  = 120;
    private const int POLL_INTERVAL_MS = 10_000;
    // Cap on the retry delay after repeated failures, such as servers being down.
    private const int MAX_BACKOFF_SECONDS = 300;

    private readonly DreamPipeline pipeline;
    private readonly Dreamer dreamer;
    private readonly LLMQueue queue;
    private readonly Func<bool> isDreamingEnabled;
    // Engram's work comes first: a dream never starts while it has some, and stops when some arrives.
    private readonly Func<bool> memoryBusy;
    private readonly Func<Thread> createDreamThread;
    private readonly Action<Thread> destroyDreamThread;
    private readonly DreamLog log;

    private Thread? dreamThread;
    private CancellationTokenSource? dreamCts;
    private Task? dreamTask;
    private DateTime lastUserActivity = DateTime.MinValue;
    private int consecutiveFailures = 0;
    private DateTime nextRetryAt = DateTime.MinValue;
    // The next dream waits until someone talks to her.
    private bool dreamedSinceActivity;
    private DateTime restUntil;
    private static readonly TimeSpan restAfterQuietDream = TimeSpan.FromHours(3);
    private DateTime? sleepUntil;
    private string                    sleepNote = "";
    private readonly CancellationTokenSource shutdownCts = new();

    internal DreamOrchestrator(
        DreamPipeline       pipeline,
        Dreamer             dreamer,
        LLMQueue            queue,
        Func<bool>          isDreamingEnabled,
        Func<bool>          memoryBusy,
        Func<Thread>        createDreamThread,
        Action<Thread>      destroyDreamThread)
    {
        this.pipeline           = pipeline;
        this.dreamer            = dreamer;
        this.queue              = queue;
        this.isDreamingEnabled  = isDreamingEnabled;
        this.memoryBusy         = memoryBusy;
        this.createDreamThread  = createDreamThread;
        this.destroyDreamThread = destroyDreamThread;
        this.log                = new DreamLog();
        dreamer.ToolCalled      = name => log.RecordToolCall(name);
    }

    internal void NotifyUserActivity()
    {
        lastUserActivity     = DateTime.Now;
        dreamedSinceActivity = false;
        sleepUntil           = null;
        sleepNote            = "";
        dreamer.ForgetSubjects();
        InterruptDream();
        // A message she was holding for the morning is said now.
        try { pipeline.SendHeldWake(now: true); } catch (Exception ex) { Shared.Logger.LogWarning("[Dream] Couldn't send the held wake message: {Err}", ex.Message); }
    }

    internal void Start() => Task.Run(WatchLoop);

    private async Task WatchLoop()
    {
        while (!shutdownCts.IsCancellationRequested)
        {
            await Task.Delay(POLL_INTERVAL_MS, shutdownCts.Token).ConfigureAwait(false);

            // Nothing else happens until then.
            if (HeldWake.Current is not null)
            {
                try { if (pipeline.SendHeldWake(now: false)) lastUserActivity = DateTime.Now; }
                catch (Exception ex) { Shared.Logger.LogWarning("[Dream] Couldn't send the held wake message: {Err}", ex.Message); }
                continue;
            }

            if (!isDreamingEnabled())
                continue;

            if (memoryBusy())
            {
                if (dreamTask is { IsCompleted: false })
                {
                    Shared.Logger.LogInformation("[Dream] Engram has work — stopping the dream so it can run first.");
                    InterruptDream();
                }
                continue;
            }

            if (dreamTask is { IsCompleted: true } && dreamer.WakeRequest is not null)
            {
                CloseDream();
                dreamer.ResetWake();
            }

            if (dreamTask is { IsCompleted: false })
                continue;
            // Resting after a quiet dream, but only for a while.
            if (dreamedSinceActivity && DateTime.Now < restUntil)
                continue;
            if (dreamedSinceActivity)
            {
                dreamedSinceActivity = false;
                Shared.Logger.LogInformation("[Dream] Rest over — dreaming again.");
            }
            if (sleepUntil is { } until)
            {
                if (DateTime.Now < until)
                    continue;
                // The note goes into this dream's opening, then is cleared.
                sleepUntil = null;
            }

            // Instead of hammering servers that are stopped.
            if (DateTime.Now < nextRetryAt)
                continue;

            TimeSpan idleFor = DateTime.Now - lastUserActivity;
            if (idleFor.TotalSeconds < IDLE_GRACE_SECONDS)
                continue;

            await RunDreamTurnAsync().ConfigureAwait(false);
        }
    }

    private async Task RunDreamTurnAsync()
    {
        if (dreamThread is null)
        {
            dreamThread = createDreamThread();
            log.Begin(dreamThread.Key);
            Shared.Logger.LogInformation("[Dream] Session started on thread {Key}.", dreamThread.Key);
        }

        dreamer.BeginDream();
        Sleep.Requested = null;
        dreamCts  = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);
        dreamTask = ExecuteDreamTurn(dreamCts);
    }

    private async Task ExecuteDreamTurn(CancellationTokenSource cts)
    {
        // No outer acquire: dreamer.Prompt acquires its own queue per step.
        try
        {
            await pipeline.ExecuteAsync(
                dreamThread!,
                dreamThread!.Key,
                prompt:          "",
                username:        "dream",
                platformContext: Anchor(),
                onDelta:         null,
                cts:             cts);
            consecutiveFailures = 0;
            nextRetryAt         = DateTime.MinValue;
            bool woke = dreamer.WakeRequest is not null;
            if (dreamer.WakeRequest is { } wake)
                log.RecordWake(wake.SendAt is { } at ? $"(held until {at:HH:mm}) {wake.Text}" : wake.Text);
            if (!woke && Sleep.Requested is { } sleep)
            {
                // Not done for the night, just waiting.
                sleepUntil = sleep.Until;
                sleepNote  = sleep.Note;
                Shared.Logger.LogInformation("[Dream] Sleeping until {At:HH:mm}.", sleep.Until);
                FinishDream(rest: false);
                return;
            }
            FinishDream(rest: !woke);
        }
        catch (OperationCanceledException)
        {
            Shared.Logger.LogInformation("[Dream] Turn interrupted — will resume when idle again.");
        }
        catch (Exception ex) when (ex.Message.Contains("exceed_context_size", StringComparison.Ordinal))
        {
            // Starting over would only repeat the same reading.
            Shared.Logger.LogWarning("[Dream] Ran out of context; ending the dream until the next quiet stretch.");
            FinishDream(rest: true);
        }
        catch (Exception ex)
        {
            consecutiveFailures++;
            int backoffSeconds = Math.Min(POLL_INTERVAL_MS / 1000 * consecutiveFailures, MAX_BACKOFF_SECONDS);
            nextRetryAt = DateTime.Now.AddSeconds(backoffSeconds);
            // After the first failure of a streak it's almost always the same trace.
            if (consecutiveFailures == 1)
                Shared.Logger.LogWarning(ex, "[Dream] Turn failed. Backing off for {Seconds}s.", backoffSeconds);
            else
                Shared.Logger.LogWarning("[Dream] Turn failed again ({Count} in a row): {Error}. Backing off for {Seconds}s.",
                    consecutiveFailures, ex.Message, backoffSeconds);
        }
        finally
        {
            // ExecuteAsync disposes the CTS in its own finally block.
            if (ReferenceEquals(dreamCts, cts))
                dreamCts = null;
        }
    }

    private string Anchor()
    {
        string anchor = DreamAnchor.PullWithGrounding();
        if (sleepNote.Length > 0)
        {
            anchor += "\n\nYou slept until now. Before you slept you wrote yourself this note: " + sleepNote;
            sleepNote = "";
        }
        return dreamer.CoveredSubjects.Count == 0 ? anchor
            : anchor + "\n\nEarlier dreams since your master user was last here already covered: " + string.Join("; ", dreamer.CoveredSubjects) + ". Pick something else.";
    }

    private void FinishDream(bool rest)
    {
        if (rest)
        {
            // Not until someone talks, only a few hours.
            dreamedSinceActivity = true;
            restUntil            = DateTime.Now.Add(restAfterQuietDream);
            Shared.Logger.LogInformation("[Dream] Ended without waking anyone; resting until {At:HH:mm}.", restUntil);
        }
        dreamTask            = null;
        // The pipeline has already disposed it, so cancelling now would throw.
        dreamCts             = null;
        CloseDream();
        dreamer.ResetWake();
    }

    private void InterruptDream()
    {
        dreamCts?.Cancel();
    }

    private void CloseDream()
    {
        InterruptDream();
        if (dreamThread is not null)
        {
            log.End(dreamThread.Key);
            destroyDreamThread(dreamThread);
            Shared.Logger.LogInformation("[Dream] Session closed.");
        }
        dreamThread = null;
        dreamCts    = null;
        dreamTask   = null;
    }

    public void Dispose()
    {
        shutdownCts.Cancel();
        try { CloseDream(); } catch { /* cancellation during shutdown is expected */ }
        shutdownCts.Dispose();
    }
}
