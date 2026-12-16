using System.Diagnostics;
using System.Text.RegularExpressions;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

/// <summary>Recall for spoken turns. It reads the likely notes between turns and while the person is still talking, which is the slow part,
/// and picks lines from them once, from the finished message. Writing memories up from half a sentence was tried, and produced nonsense.</summary>
internal sealed partial class GraphPipeline
{
    // Its own thread: typed Recall writes its answer out and has tools, and mixing the two confused both.
    private const string SPEECH_RECALL_CODE = "memory-voice";
    private const int SPEECH_RECALL_MAX_TOKENS = 120;
    private const int MAX_REQUESTS = 3;
    private const int ENOUGH_LINES = 8;
    // Only for when something has gone wrong: answering without it, she said she didn't remember things she did. What it finds later reaches
    // her with the next thing they say.
    private static readonly TimeSpan recallGrace = TimeSpan.FromSeconds(5);
    private const string STILL_LOOKING =
        "(You are still looking through your memory for this one. If the answer depends on something you would have to remember, say you're trying to remember it. Never guess, and don't say you don't know.)";

    private static Thread SpeechRecallThread(Thread thread, CustomAgent walker)
    {
        Thread recall = thread.GetOrCreateChild(SPEECH_RECALL_CODE, walker.Name, () => NewOwnThread(thread, SPEECH_RECALL_CODE, walker, tools: false));
        recall.Lines ??= new NoteLines();
        return recall;
    }

    /// <summary>Reads the notes for what has been heard so far.</summary>
    internal async Task RecallAhead(Thread thread, string username, string heard, CancellationToken ct)
    {
        if (memory is null || !thread.HasMemoryAccess || !AnswersWithLines(thread) || !customAgents.TryGetValue(SystemAgents.Walker, out CustomAgent? walker))
            return;
        Thread recall = SpeechRecallThread(thread, walker);
        // Busy with an earlier part of the sentence: more is on its way, or the finished message.
        if (!recall.RunLock.Wait(0, CancellationToken.None))
            return;
        NoteLines lines = recall.Lines!;
        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            MemoryApi api = Api(thread);
            string soFar = SoFar(thread);
            if (!api.LayOut(heard, soFar, lines, MemoryApi.When.Talking))
                return;
            await Ask(recall, walker, username, ".", ct, readOnly: true);
            Shared.Logger.LogInformation("[Recall] ({Thread}) read ahead in {Sec:F1}s, {Chars} characters of notes.", thread.Key, sw.Elapsed.TotalSeconds, lines.LaidOutChars);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Shared.Logger.LogWarning("[Recall] ({Thread}) looking early failed, the finished message will do it: {Error}", thread.Key, ex.Message); }
        finally
        {
            recall.History.Clear();
            recall.RunLock.Release();
        }
    }

    /// <summary>Between turns: puts the conversation and the notes it is about in front of Recall, as the next message is mostly about the same things.</summary>
    internal async Task GetReadyToRecall(Thread thread, string username, CancellationToken ct)
    {
        if (memory is null || !thread.HasMemoryAccess || !AnswersWithLines(thread) || !customAgents.TryGetValue(SystemAgents.Walker, out CustomAgent? walker))
            return;
        Thread recall = SpeechRecallThread(thread, walker);
        if (!recall.RunLock.Wait(0, CancellationToken.None))
            return;
        try
        {
            recall.Lines!.StartOver();
            if (Api(thread).LayOut(LastSaid(thread) ?? "", SoFar(thread), recall.Lines, MemoryApi.When.Between))
                await Ask(recall, walker, username, ".", ct, readOnly: true);
        }
        finally
        {
            recall.History.Clear();
            recall.RunLock.Release();
        }
    }

    // Searched with their message before this one, for "and what about her?". The conversation summary that typed chats use put a dozen
    // words from earlier into every search, which buried what was just said.
    private MemoryApi Api(Thread thread) =>
        new(memory!, thread, LastSaid(thread), thread.IsGuarded ? PrivacyMode.Guarded : PrivacyMode.Unrestricted);

    private const int MESSAGES_SO_FAR = 8;

    private static string? LastSaid(Thread thread)
    {
        List<ThreadMessage> chat = thread.GetChatHistory();
        // The one being answered is in the history once it is finished, and not before.
        IEnumerable<ThreadMessage> before = chat.Count > 0 && chat[^1].Role == MessageRole.User ? chat.SkipLast(1) : chat;
        return before.LastOrDefault(m => m.Role == MessageRole.User) is { } last ? VoiceNotes.Strip(Thread.WithoutStamp(last.Content)) : null;
    }

    // Leaves out the message being answered, which comes after the notes.
    private static string SoFar(Thread thread)
    {
        List<ThreadMessage> chat = thread.GetChatHistory();
        if (chat.Count > 0 && chat[^1].Role == MessageRole.User)
            chat = chat[..^1];
        return string.Join("\n", chat.TakeLast(MESSAGES_SO_FAR).Select(m => $"{m.Username}: {VoiceNotes.Strip(m.Content)}"));
    }

    // Each lot of notes is a message of its own, with the question in another after them. The model can only pick up again at the start of
    // the last message it was given, so notes sharing a message with the question were read a second time when it changed.
    private static async Task<string> Ask(Thread recall, CustomAgent walker, string username, string question, CancellationToken ct, bool readOnly = false)
    {
        if (recall.History.Count == 0)
            foreach (string notes in recall.Lines!.LaidOut)
                recall.History.Add(new Prompt { AuthorName = username, Text = notes, SentText = notes, Timestamp = DateTime.Now, OnItsOwn = true });
        recall.History.Add(new Prompt { AuthorName = username, Text = question, Timestamp = DateTime.Now, OnItsOwn = true });
        using IDisposable _ = CustomAgent.Resolve(SystemAgents.QUICK_RECALL_PROMPT);
        string answer = await walker.Prompt(recall, question, new PromptOptions
        {
            Username = username, Ct = ct, UserMessagePreadded = true, WarmOnly = readOnly, MaxTokensOverride = SPEECH_RECALL_MAX_TOKENS,
        });
        return Regex.Replace(answer, @"<!--ari-[^>]*-->", "").Trim();
    }

    private async Task<string?> RecallForSpeech(Thread thread, CustomAgent walker, string username, string message, CancellationToken ct)
    {
        string nothing = thread.MemoryDeltaThisTurn ? Agent.NOTHING_NEW : Agent.NOTHING_YET;
        Task<string?>? late = thread.LateRecall;
        Task<string?> now = ChooseLines(thread, walker, username, VoiceNotes.Strip(message), nothing, ct);
        bool inTime = await Task.WhenAny(now, Task.Delay(recallGrace, ct)) == now;
        ct.ThrowIfCancellationRequested();
        string? found = inTime ? await now : null;
        thread.LateRecall = inTime ? null : now;
        if (!inTime)
            Shared.Logger.LogInformation("[Recall] ({Thread}) not done after {Sec:F1}s, so the reply starts without it.", thread.Key, recallGrace.TotalSeconds);

        List<string> parts = [];
        if (late is { IsCompletedSuccessfully: true, Result: { } earlier } && !Agent.FoundNothing(earlier))
            parts.Add(earlier);
        if (inTime && !Agent.FoundNothing(found))
            parts.Add(found!);
        if (!inTime)
            parts.Add(STILL_LOOKING);
        return parts.Count == 0 ? nothing : string.Join("\n\n", parts);
    }

    // Never throws for a failed search: it costs the memories, not the reply.
    private async Task<string?> ChooseLines(Thread thread, CustomAgent walker, string username, string message, string nothing, CancellationToken ct)
    {
        Thread recall = SpeechRecallThread(thread, walker);
        NoteLines lines = recall.Lines!;
        await recall.RunLock.WaitAsync(ct);
        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            MemoryApi api = Api(thread);
            string soFar = SoFar(thread);
            api.LayOut(message, soFar, lines, MemoryApi.When.Finished);
            string answer = await Ask(recall, walker, username, api.Question(message, username, soFar, lines), ct);
            // With this much already chosen she can answer, and looking further is only a longer silence.
            List<string> requests = NoteLines.LinesIn(answer) >= ENOUGH_LINES ? [] : NoteLines.Requests(answer).Take(MAX_REQUESTS).ToList();
            if (requests.Count > 0 && api.Fetch(requests, lines.LastTerms, lines) is { } fetched)
                answer += "\n" + await Ask(recall, walker, username, fetched, ct);

            // What she was really sent, so a turn they cut short doesn't count as told.
            List<string> sent = thread.MemoryDeltaThisTurn
                ? thread.History.Skip(thread.ContextStart).OfType<Prompt>().Select(p => p.SentText ?? "").Where(t => t.Length > 0).ToList() : [];
            string result = lines.Expand(answer, line => sent.Any(t => t.Contains(line, StringComparison.Ordinal))) ?? nothing;
            Shared.Logger.LogInformation("[Recall] ({Thread}) chose {Answer} in {Sec:F1}s → {Chars} characters of notes.", thread.Key, answer.ReplaceLineEndings(" "), sw.Elapsed.TotalSeconds, result.Length);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return nothing; }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning(ex, "[Recall] ({Thread}) failed, so the reply goes without memories. {Error}", thread.Key, ex.Message);
            return PipelineGraph.MEMORY_UNAVAILABLE_TEXT;
        }
        finally
        {
            recall.History.Clear();
            lines.StartOver();
            recall.RunLock.Release();
        }
    }
}
