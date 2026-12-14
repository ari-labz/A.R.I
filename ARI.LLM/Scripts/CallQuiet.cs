namespace ARI.LLM;

/// <summary>Memory saving and dreaming stop while anyone is on a call and carry on when it ends: they share the graphics chip with her voice.</summary>
internal static class CallQuiet
{
    private static readonly object gate = new();
    private static int open;
    private static CancellationTokenSource begun = new();
    private static TaskCompletionSource over = Done();

    private static TaskCompletionSource Done()
    {
        TaskCompletionSource done = new();
        done.SetResult();
        return done;
    }

    public static void Enter()
    {
        CancellationTokenSource starting;
        lock (gate)
        {
            if (open++ > 0)
                return;
            over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            starting = begun;
        }
        starting.Cancel();
    }

    public static void Leave()
    {
        lock (gate)
        {
            if (--open > 0)
                return;
            begun = new CancellationTokenSource();
            over.SetResult();
        }
    }

    /// <summary>Waits out any call, then gives what is cancelled when the next one begins.</summary>
    public static async Task<CancellationToken> Wait(CancellationToken ct)
    {
        while (true)
        {
            Task waiting;
            lock (gate)
            {
                if (open == 0)
                    return begun.Token;
                waiting = over.Task;
            }
            await waiting.WaitAsync(ct);
        }
    }
}
