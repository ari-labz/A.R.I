using System.Security.Claims;
using ARI.LLM;

namespace ARI.API.Auth;

// The same rule as ThreadsController, for the raw WebSockets.
public static class ThreadAccess
{
    // Admins can use any thread, everyone else only their own; a key with no thread yet is claimed by whoever creates it.
    public static bool IsClientKey(string key) => key.StartsWith("web-", StringComparison.Ordinal) || key.StartsWith("client-", StringComparison.Ordinal);

    public static bool CanUse(ClaimsPrincipal user, LLMModule llm, string threadKey)
    {
        if (user.IsAdmin())
            return true;
        // Only keys the server hands out can be claimed, so integration names (a Discord conversation) can't be taken first by someone else.
        if (!llm.Threads.TryGetValue(threadKey, out LLM.Thread? thread))
        {
            // Saved conversations still belong to their owner.
            if (llm.GetPersistedInfo(threadKey) is { } saved)
                return saved.OwnerId is not null && saved.OwnerId == user.FindFirstValue(ClaimTypes.NameIdentifier);
            return IsClientKey(threadKey);
        }
        string? id = user.FindFirstValue(ClaimTypes.NameIdentifier);
        return id is not null && thread.OwnerId == id;
    }
}
