using System.Collections.Concurrent;

namespace ARI.LLM;

internal enum ApprovalDecision { Deny, Allow, Always }

internal static class ToolApprovals
{
    // Segment lets the app offer always-allow for a shell command.
    internal sealed record Pending(string Id, string Title, string Command, CommandSegment? Segment = null);

    internal static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    internal static Action<string>? Notify;

    // A turn runs its tool calls one at a time.
    private static readonly ConcurrentDictionary<string, (Pending Request, TaskCompletionSource<ApprovalDecision> Answer)> open = new();

    internal static async Task<bool> RequestAsync(Thread thread, string title, string command) =>
        await DecideAsync(thread, title, command) != ApprovalDecision.Deny;

    internal static async Task<ApprovalDecision> DecideAsync(Thread thread, string title, string command, CommandSegment? segment = null)
    {
        if (!thread.IsAdminChat)
            return ApprovalDecision.Deny;

        Pending request = new(Guid.NewGuid().ToString("N"), title, command, segment);
        TaskCompletionSource<ApprovalDecision> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        open[thread.Key] = (request, answer);
        Notify?.Invoke(thread.Key);
        try { return await answer.Task.WaitAsync(Timeout, thread.Ct); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return ApprovalDecision.Deny; }
        finally
        {
            open.TryRemove(thread.Key, out _);
            Notify?.Invoke(thread.Key);
        }
    }

    internal static Pending? Get(string threadKey) => open.TryGetValue(threadKey, out (Pending Request, TaskCompletionSource<ApprovalDecision> Answer) o) ? o.Request : null;

    internal static bool Resolve(string threadKey, string id, ApprovalDecision decision)
        => open.TryGetValue(threadKey, out (Pending Request, TaskCompletionSource<ApprovalDecision> Answer) o) && o.Request.Id == id && o.Answer.TrySetResult(decision);
}
