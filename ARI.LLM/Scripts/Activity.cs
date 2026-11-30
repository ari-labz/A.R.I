using ARI.Common;

namespace ARI.LLM;

public static class Activity
{
    // Defaults to true so background work can start at boot.
    public static bool IsIdle() => Modules.Llm?.IsIdle ?? true;
}
