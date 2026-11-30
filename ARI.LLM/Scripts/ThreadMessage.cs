namespace ARI.LLM;

public record ThreadMessage(MessageRole Role, string Username, string Content,
    IReadOnlyList<IReadOnlyList<HistoryToolCall>>? ToolBatches = null, Prompt? Source = null);

public record HistoryToolCall(string Name, string Args, string Result);
