using System.Collections.Concurrent;

namespace ARI.LLM;

public sealed class SpeechSteeringContext
{
    private readonly ConcurrentQueue<string> pendingPartials = new();
    private volatile bool isFinished;

    public void AddPartial(string text)
    {
        if (!isFinished)
            pendingPartials.Enqueue(text);
    }

    public void Finish() => isFinished = true;

    internal bool UserStillTalking => !isFinished || !pendingPartials.IsEmpty;

    internal string? ConsumeAll()
    {
        List<string> parts = new();
        while (pendingPartials.TryDequeue(out string? p))
            parts.Add(p);
        return parts.Count > 0 ? string.Join(" ", parts) : null;
    }
}
