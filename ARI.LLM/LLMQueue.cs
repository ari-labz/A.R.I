namespace ARI.LLM;

// Ties are FIFO.
public enum InferencePriority { Subagent = -2, Background = -1, Dream = -1, Normal = 1, Voice = 2 }

// Only one prompt runs on the server at a time.
internal sealed class LLMQueue
{
    private readonly object _lock = new();
    private bool _running;

    private int holderPriority;
    private CancellationTokenSource? holderPreempt;

    private readonly PriorityQueue<(TaskCompletionSource<bool> Tcs, CancellationTokenRegistration Reg, int Priority), int> _waiting = new();

    internal async Task<Slot> AcquireAsync(InferencePriority priority, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        TaskCompletionSource<bool>? tcs = null;

        lock (_lock)
        {
            if (!_running)
            {
                _running = true;
                return Hold((int)priority);
            }

            if ((int)priority >= 0 && holderPriority < 0)
                holderPreempt?.Cancel();

            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration reg = ct.Register(() =>
            {
                lock (_lock) { tcs.TrySetCanceled(ct); }
            });
            _waiting.Enqueue((tcs, reg, (int)priority), -(int)priority);
        }

        // Cancelled while waiting: the slot was never held.
        await tcs.Task;
        lock (_lock)
            return new Slot(this, holderPreempt!.Token);
    }

    // Caller holds the lock.
    private Slot Hold(int priority)
    {
        holderPreempt?.Dispose();
        holderPriority = priority;
        holderPreempt  = new CancellationTokenSource();
        return new Slot(this, holderPreempt.Token);
    }

    private void Release()
    {
        lock (_lock)
        {
            while (_waiting.Count > 0)
            {
                (TaskCompletionSource<bool> tcs, CancellationTokenRegistration reg, int priority) = _waiting.Dequeue();
                reg.Dispose();
                if (tcs.Task.IsCompleted)
                    continue;
                Hold(priority);
                if (tcs.TrySetResult(true))
                    // Handed off; this server's turn stays running.
                    return;
                // Already cancelled, so the next waiter is tried.
            }

            _running = false;
        }
    }

    // Preempted fires when a live reply is waiting.
    internal sealed class Slot : IDisposable
    {
        private readonly LLMQueue queue;
        private bool disposed;
        internal CancellationToken Preempted { get; }

        internal Slot(LLMQueue queue, CancellationToken preempted)
        {
            this.queue = queue;
            Preempted = preempted;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            queue.Release();
        }
    }
}
