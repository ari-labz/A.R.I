using ARI.Common;

namespace ARI.VoiceSynthesis;

// Always registered: it reports not ready while setup is incomplete.
public class VoiceSynthesisModule : IVoiceSynthesisModule
{
    private readonly object _lock = new();
    private TrainingJob? current;

    public bool IsSetupComplete { get; private set; }
    public void MarkSetupComplete() => IsSetupComplete = true;
    public void MarkSetupIncomplete() => IsSetupComplete = false;

    public TrainingJob? Current
    {
        get { lock (_lock) return current; }
    }

    public TrainingJob Start(IVoiceTrainer trainer, string modelName, CancellationToken appStopping)
    {
        lock (_lock)
        {
            if (current?.IsRunning == true)
                throw new InvalidOperationException("A training job is already running.");

            TrainingJob job = new(modelName, appStopping);
            current = job;
            job.Run(trainer);
            return job;
        }
    }
}

public class TrainingJob
{
    private readonly List<TrainingProgressEvent> events = new();
    private readonly CancellationTokenSource cts;

    public string  JobId     { get; } = Guid.NewGuid().ToString("N")[..8];
    public string ModelName { get; }
    public bool IsRunning { get; private set; } = true;
    public bool IsSuccess { get; private set; }
    public string? Error { get; private set; }
    public string? Checkpoint { get; private set; }
    public bool IsPaused => Checkpoint == "paused";

    public IReadOnlyList<TrainingProgressEvent> Events
    {
        get { lock (events) return events.ToList(); }
    }

    internal TrainingJob(string modelName, CancellationToken appStopping)
    {
        ModelName = modelName;
        cts      = CancellationTokenSource.CreateLinkedTokenSource(appStopping);
    }

    internal void Run(IVoiceTrainer trainer)
    {
        InOrder progress = new(p => AddEvent(p.Step, p.Percent, p.Detail));

        _ = Task.Run(async () =>
        {
            try
            {
                Checkpoint = await trainer.Train(progress, cts.Token);
                IsSuccess  = true;
                if (IsPaused)
                    Finish("Paused", -1, "Training is paused");
                else
                    Finish("Complete", 100, "The voice is ready");
            }
            catch (OperationCanceledException)
            {
                Error = "Training cancelled.";
                Finish("Cancelled", 0, null);
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                Finish("Error", 0, ex.Message);
            }
        }, cts.Token);
    }

    public void Cancel() => cts.Cancel();

    // Progress<T> hands each report to the thread pool, so they arrived out of order.
    private sealed class InOrder(Action<TrainingProgress> add) : IProgress<TrainingProgress>
    {
        public void Report(TrainingProgress value) => add(value);
    }

    private void Finish(string step, int pct, string? detail)
    {
        lock (events)
        {
            events.Add(new TrainingProgressEvent(step, pct, detail, DateTime.UtcNow, IsLast: true));
            IsRunning = false;
        }
    }

    private void AddEvent(string step, int pct, string? detail)
    {
        lock (events)
            events.Add(new TrainingProgressEvent(step, pct, detail, DateTime.UtcNow));
    }
}

public record TrainingProgressEvent(string Step, int Percent, string? Detail, DateTime Timestamp, bool IsLast = false);
