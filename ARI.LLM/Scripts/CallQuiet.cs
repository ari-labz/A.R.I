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

    public static bool OnCall
    {
        get
        {
            lock (gate)
                return open > 0;
        }
    }

    /// <summary>Runs work only between calls. A call that starts in the middle stops it, and it begins again when the call is over.</summary>
    public static async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default)
    {
        while (true)
        {
            CancellationToken callBegan = await Wait(ct);
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct, callBegan);
            try
            {
                T result = await work(stop.Token);
                // Work that was stopped may hand back a part of its answer instead of throwing.
                if (!callBegan.IsCancellationRequested)
                    return result;
            }
            catch (OperationCanceledException) when (callBegan.IsCancellationRequested && !ct.IsCancellationRequested) { }
        }
    }
}
