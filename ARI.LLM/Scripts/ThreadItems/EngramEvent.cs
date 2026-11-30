namespace ARI.LLM;

public class EngramEvent : ThreadItem
{
    public required IReadOnlyList<NoteChange> Changes { get; init; }
    // Memory events are UI-only.

    public override string ToString()
    {
        IEnumerable<string> parts = Changes.Select(c => c.Op == "created"
            ? $"added \"{c.Title}\""
            : $"updated \"{c.Title}\"");
        return $"[{Timestamp:HH:mm}] [Memory] {string.Join(", ", parts)}";
    }
}
