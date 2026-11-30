namespace ARI.LLM;

// Added once the command finishes, which may be long after its input.
public class CommandResponse : ThreadItem
{
    public required string Response { get; init; }

    public override string ToString() => $"[{Timestamp:HH:mm}] {Response}";
}
