namespace ARI.LLM;

internal sealed class TalkingAgent : Dialogue
{
    // Cleared in a finally block so a failed turn can't leave it set.
    internal SpeechSteeringContext? Steering { get; set; }

    // A live conversation outranks everything on the queue.
    public TalkingAgent() { Priority = (int)InferencePriority.Voice; }

    // After a reply she sometimes went on to write both sides of the conversation, and all of it was spoken.
    internal override string[] StopAt => ["\n---", "\nUser:", "\nARI:"];

    internal override string? OnStreamingDelta(Thread thread, string delta)
    {
        if (Steering is null || !Steering.UserStillTalking)
            return null;
        return Steering.ConsumeAll();
    }
}
