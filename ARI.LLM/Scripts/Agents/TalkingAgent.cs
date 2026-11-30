namespace ARI.LLM;

internal sealed class TalkingAgent : Dialogue
{
    // Cleared in a finally block so a failed turn can't leave it set.
    internal SpeechSteeringContext? Steering { get; set; }

    // A live conversation outranks everything on the queue.
    public TalkingAgent() { Priority = (int)InferencePriority.Voice; }

    internal override string? OnStreamingDelta(Thread thread, string delta)
    {
        if (Steering is null || !Steering.UserStillTalking)
            return null;
        return Steering.ConsumeAll();
    }
}
