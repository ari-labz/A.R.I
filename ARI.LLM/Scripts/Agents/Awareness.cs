using System.Text;

namespace ARI.LLM;

internal class Awareness : Agent
{
    public Awareness() { }

    internal override bool SuppressLog => true;

    // A microphone in the room also hears people talking to each other.
    private const string VOICE_FRAMING =
        "This is speech a microphone in the room picked up, not a chat message. It did not say Ari's name and did not " +
        "come right after she spoke. Someone on the phone, talking to another person, or a TV or radio is OVERHEARD. " +
        "Only say ADDRESSED if it is plainly a request or question meant for an assistant.";

    internal async Task<bool> IsAddressed(string transcript, string? context = null, CancellationToken ct = default)
    {
        Thread ephemeral = new Thread(ThreadPipeline.Dialogue, $"__aware_{Guid.NewGuid():N}") { Internal = true };
        string prompt = string.IsNullOrEmpty(context)
            ? $"{VOICE_FRAMING}\nTranscript: \"{transcript}\""
            : $"{VOICE_FRAMING}\n{context}\nTranscript: \"{transcript}\"";
        string result = await Prompt(ephemeral, prompt, new PromptOptions { MaxTokensOverride = 8, Ct = ct });
        return result.Trim().StartsWith("ADDRESSED", StringComparison.OrdinalIgnoreCase);
    }

    internal async Task<bool> ShouldRespond(IReadOnlyList<ThreadMessage> recentMessages, string latestMessage, CancellationToken ct = default)
    {
        Thread ephemeral = new Thread(ThreadPipeline.Dialogue, $"__aware_{Guid.NewGuid():N}") { Internal = true };

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("Recent chat:");
        foreach (ThreadMessage msg in recentMessages)
            sb.AppendLine($"  {msg.Username}: {msg.Content}");
        sb.AppendLine();
        sb.AppendLine($"Latest message: {latestMessage}");

        string result = await Prompt(ephemeral, sb.ToString(), new PromptOptions { MaxTokensOverride = 8, Ct = ct });
        return result.Trim().StartsWith("ADDRESSED", StringComparison.OrdinalIgnoreCase);
    }
}
