using System.Collections.Concurrent;

namespace ARI.LLM;

internal static class ParentReports
{
    internal sealed record Report(string FromKey, string Text);

    private static readonly ConcurrentDictionary<string, ConcurrentQueue<Report>> inbox = new();

    internal static Action<string>? Nudge { get; set; }

    internal static void Send(string parentKey, string fromKey, string text)
    {
        inbox.GetOrAdd(parentKey, _ => new()).Enqueue(new Report(fromKey, text));
        Nudge?.Invoke(parentKey);
    }

    internal static bool HasAny(string parentKey) => inbox.TryGetValue(parentKey, out ConcurrentQueue<Report>? q) && !q.IsEmpty;

    internal static string? TakeFrom(string parentKey, string fromKey)
    {
        if (!inbox.TryGetValue(parentKey, out ConcurrentQueue<Report>? q))
            return null;
        lock (q)
        {
            List<Report> all = new();
            while (q.TryDequeue(out Report? r))
                all.Add(r);
            Report? hit = all.FirstOrDefault(r => r.FromKey == fromKey);
            foreach (Report r in all)
                if (!ReferenceEquals(r, hit))
                    q.Enqueue(r);
            return hit?.Text;
        }
    }

    internal static string? TakeAll(string parentKey)
    {
        if (!inbox.TryGetValue(parentKey, out ConcurrentQueue<Report>? q))
            return null;
        List<string> texts = new();
        lock (q)
            while (q.TryDequeue(out Report? r))
                texts.Add(r.Text);
        return texts.Count == 0 ? null : string.Join("\n\n", texts);
    }
}
