namespace ARI.LLM;

public class CommandInput : ThreadItem
{
    public required string Input { get; init; }

    public override string ToString() => $"[{Timestamp:HH:mm}] {Input}";
}
