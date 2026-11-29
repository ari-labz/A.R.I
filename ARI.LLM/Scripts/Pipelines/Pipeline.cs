using System.Collections.Concurrent;

namespace ARI.LLM;

internal abstract class Pipeline
{
    protected abstract Agent   PrimaryAgent { get; }
    protected abstract string  PipelineName { get; }

    private readonly ConcurrentDictionary<string, CancellationTokenSource> processingThreads;
    private readonly ConcurrentDictionary<string, LiveCallInfo>             liveCalls;
    protected readonly Action<string>                                        notifyWatchers;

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

        // internalPrompt: the framework is speaking, not the user (a dialogue→coder handoff). It's added as an
        // InternalPrompt — in the model's context, hidden from the chat UI, and not a user line for Engram.
        if (internalPrompt)
        {
            effectivePrompt = prompt;
            thread.AddItem(new InternalPrompt { AuthorName = "system", Text = prompt, Timestamp = DateTime.Now, IsVisible = false });
        }
        else
        {
            thread.AddItem(new Prompt
            {
                AuthorName  = username,
                Text        = prompt,
                Timestamp   = DateTime.Now,
                Attachments = messageAttachments is { Count: > 0 } ? messageAttachments : null,
            });
            SessionRecorder.ChatLine(thread, threadKey, username, prompt, messageAttachments);
        }

        // Everything this prompt sets off — Memory's recall, Context's summariser, the primary agent,
        // any sub-thread — records under one exchange id, so the fan-out reassembles from its separate
        // files later. The scope is async-local, so concurrent threads never share one.
        using IDisposable? exchange = SessionRecorder.BeginExchange(threadKey, username, prompt);
        thread.Edits.BeginTurn();   // this reply's file changes undo as one step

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
            // A message sent while she was busy but before any agent started (recall, summarising) is queued; if no agent picked it up,
            // keep it in the chat so the next turn reads it.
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
