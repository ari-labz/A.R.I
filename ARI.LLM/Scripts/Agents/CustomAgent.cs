namespace ARI.LLM;

internal sealed class CustomAgent : Agent
{
    [System.Text.Json.Serialization.JsonPropertyName("messagePrompt")] public string? MessagePrompt { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("system")] public bool IsSystem { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("pathways")] public List<PathwayTool>? Pathways { get; init; }

    private static readonly AsyncLocal<string?> resolved = new();

    // Per async flow, so parallel runs don't share it.
    internal static IDisposable Resolve(string systemPrompt)
    {
        string? previous = resolved.Value;
        resolved.Value = systemPrompt;
        return new Restore(previous);
    }

    internal override string BuildSystemPrompt(Thread thread) => resolved.Value ?? AgentPrompt;

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => resolved.Value = previous;
    }
}
