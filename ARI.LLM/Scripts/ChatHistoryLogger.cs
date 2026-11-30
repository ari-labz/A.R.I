using ARI.Common;
using Microsoft.Extensions.Logging;
using System.Text;

namespace ARI.LLM;

/// <summary>
/// Maintains a plain-text transcript of each user-facing thread under ChatHistory (one .txt
/// file per thread, named by thread key). Rewritten after every completed exchange so the file
/// always reflects the full conversation.
///
/// Purpose: zip the folder and hand it to Claude when reporting an issue, instead of screenshots.
/// Best-effort — any failure here is swallowed so it can never disrupt a conversation.
/// </summary>
internal static class ChatHistoryLogger
{
    private static readonly object writeGate = new();

    /// <summary>Rewrites the transcript file for <paramref name="thread"/> from its full history.</summary>
    internal static void Write(Thread thread)
    {
        try
        {
            string file = Path.Combine(Paths.ChatHistory, $"{Sanitize(thread.Key)}.txt");

            StringBuilder sb = new();
            sb.AppendLine($"Thread:   {thread.Key}");
            if (!string.IsNullOrWhiteSpace(thread.Label)) sb.AppendLine($"Label:    {thread.Label}");
            sb.AppendLine($"Pipeline: {thread.Pipeline}");
            sb.AppendLine(new string('=', 70));
            sb.AppendLine();

            foreach (ThreadItem item in thread.History)
            {
                string? line = Render(item);
                if (line is null)
                    continue;
                sb.AppendLine(line);
                sb.AppendLine();
            }

            lock (writeGate)
                File.WriteAllText(file, sb.ToString());
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[ChatHistoryLogger] failed to write transcript for {Key}: {Error}", thread.Key, ex.Message);
        }
    }

    /// <summary>Renders the user/ARI turns. Streaming responses, empty cancelled ones and internal items are skipped.</summary>
    private static string? Render(ThreadItem item) => item switch
    {
        Prompt u => $"[{u.Timestamp:yyyy-MM-dd HH:mm:ss}] {u.AuthorName}: {u.Text}{Attachments(u)}",
        Response { State: State.Complete } r => $"[{r.Timestamp:yyyy-MM-dd HH:mm:ss}] ARI: {r.ContentText}",
        // A reply the user stopped keeps what had been written, marked, so the transcript shows what was said before the interruption.
        Response { State: State.Cancelled } r when !string.IsNullOrWhiteSpace(r.ContentText) => $"[{r.Timestamp:yyyy-MM-dd HH:mm:ss}] ARI: {r.ContentText}\n[interrupted by the user]",
        _ => null,
    };

    private static string Attachments(Prompt u) =>
        u.Attachments is { Count: > 0 } a ? $"  [attachments: {string.Join(", ", a.Select(x => x.Name))}]" : "";

    private static string Sanitize(string name)
    {
        StringBuilder sb = new(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 || c is ':' or ' ' ? '_' : c);
        return sb.ToString();
    }
}
