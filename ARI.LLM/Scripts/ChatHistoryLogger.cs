using ARI.Common;
using Microsoft.Extensions.Logging;
using System.Text;

namespace ARI.LLM;

internal static class ChatHistoryLogger
{
    private static readonly object writeGate = new();

    internal static void Write(Thread thread)
    {
        try
        {
            string file = Path.Combine(Paths.ChatHistoryForWriting, $"{Sanitize(thread.Key)}.txt");

            StringBuilder sb = new();
            sb.AppendLine($"Thread:   {thread.Key}");
            if (!string.IsNullOrWhiteSpace(thread.Label))
                sb.AppendLine($"Label:    {thread.Label}");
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

    private static string? Render(ThreadItem item) => item switch
    {
        Prompt u => $"[{u.Timestamp:yyyy-MM-dd HH:mm:ss}] {u.AuthorName}: {u.Text}{Attachments(u)}",
        Response { State: State.Complete } r => $"[{r.Timestamp:yyyy-MM-dd HH:mm:ss}] ARI: {r.ContentText}",
        // So a stopped reply isn't mistaken for a finished one.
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
