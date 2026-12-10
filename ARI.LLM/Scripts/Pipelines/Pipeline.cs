using System.Collections.Concurrent;

namespace ARI.LLM;

internal abstract class Pipeline
{
    protected abstract Agent PrimaryAgent { get; }
    protected abstract string PipelineName { get; }

    private readonly ConcurrentDictionary<string, CancellationTokenSource> processingThreads;
    private readonly ConcurrentDictionary<string, LiveCallInfo> liveCalls;
    protected readonly Action<string> notifyWatchers;

    protected Pipeline(
        ConcurrentDictionary<string, CancellationTokenSource> processingThreads,
        ConcurrentDictionary<string, LiveCallInfo>             liveCalls,
        Action<string>                                          notifyWatchers)
    {
        this.processingThreads = processingThreads;
        this.liveCalls         = liveCalls;
        this.notifyWatchers    = notifyWatchers;
    }

    internal async Task<string> ExecuteAsync(
        Thread               thread,
        string               threadKey,
        string               prompt,
        string               username,
        string?              platformContext,
        Func<string, Task>?  onDelta,
        CancellationTokenSource cts,
        List<Attachment>?    messageAttachments = null,
        string?              localPath          = null,
        Func<string, Task>?  onTextDelta        = null,
        bool                 internalPrompt     = false)
    {
        LiveCallInfo liveCall = BuildLiveCall(threadKey);
        liveCalls[threadKey] = liveCall;
        thread.SetLiveCall(liveCall);

        string effectivePrompt = thread.History.Count > 0 && thread.History[^1] is Prompt prev
            ? $"{prev.Text}\n{prompt}"
            : prompt;

        // The framework is speaking, not the user.
        if (internalPrompt)
        {
            effectivePrompt = prompt;
            thread.AddItem(new InternalPrompt { AuthorName = "system", Text = prompt, Timestamp = DateTime.Now, IsVisible = false });
        }
        else
        {
            Prompt said = new()
            {
                AuthorName  = username,
                Text        = prompt,
                Timestamp   = DateTime.Now,
                Attachments = messageAttachments is { Count: > 0 } ? messageAttachments : null,
            };
            thread.AddItem(said);
            BrainFeed.Gather(thread, threadKey, said);
            SessionRecorder.ChatLine(thread, threadKey, username, prompt, messageAttachments);
        }

        using IDisposable? exchange = SessionRecorder.BeginExchange(threadKey, username, prompt);
        // This reply's file changes undo as one step.
        thread.Edits.BeginTurn();

        try
        {
            string reply = await RunAsync(thread, threadKey, effectivePrompt, username, platformContext, onDelta, cts, localPath, onTextDelta);
            SessionRecorder.ChatLine(thread, threadKey, "ARI", reply);
            return reply;
        }
        catch (OperationCanceledException)
        {
            thread.preserveOnCancel = false;
            throw;
        }
        finally
        {
            liveCalls.TryRemove(threadKey, out _);
            while (thread.Interjections.TryDequeue(out (string User, string Text, List<Attachment> Attachments, string? ClientId) late))
            {
                thread.History.Add(new Prompt { AuthorName = late.User, Text = late.Text, ClientId = late.ClientId, Attachments = late.Attachments.Count > 0 ? late.Attachments : null });
                SessionRecorder.ChatLine(thread, threadKey, late.User, late.Text, late.Attachments, "while ARI was replying");
            }
            thread.ClearMessageAttachments();
            processingThreads.TryRemove(new KeyValuePair<string, CancellationTokenSource>(threadKey, cts));
            cts.Dispose();
            notifyWatchers(threadKey);
        }
    }

    protected abstract LiveCallInfo BuildLiveCall(string threadKey);

    protected abstract Task<string> RunAsync(
        Thread               thread,
        string               threadKey,
        string               effectivePrompt,
        string               username,
        string?              platformContext,
        Func<string, Task>?  onDelta,
        CancellationTokenSource cts,
        string?              localPath,
        Func<string, Task>?  onTextDelta = null);
}
