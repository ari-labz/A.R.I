using System.Text.Json;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

// A closed thread leaves nothing behind but the memories Engram took from it. Called only after the delete gate, so Engram has read
// everything first; a thread kept by Persistent Threads is cleaned when its saved copy is deleted instead.
internal static class ThreadTraces
{
    private static readonly TimeSpan QUEUE_CHECK = TimeSpan.FromSeconds(30);

    // A closed thread's snapshot waits in Engram's queue until Engram has read it, and the queue file is itself a copy of the
    // conversation: clean up only once no snapshot of this thread is left, however long that takes.
    internal static void DeleteWhenSwept(string threadKey)
    {
        _ = Task.Run(async () =>
        {
            while (Queued(threadKey))
                await Task.Delay(QUEUE_CHECK);
            DeleteAll(threadKey);
        });
    }

    private static bool Queued(string threadKey)
    {
        string safe = string.Concat(threadKey.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' ? ch : '_'));
        return new[] { Paths.ServerDir("MemoryQueue"), Paths.ServerDir("MemoryQueue.devrun") }
            .Any(dir => Directory.Exists(dir) && Directory.EnumerateFiles(dir).Any(f => Path.GetFileName(f).EndsWith("_" + safe + ".jsonl", StringComparison.Ordinal)));
    }

    internal static void DeleteAll(string threadKey)
    {
        if (string.IsNullOrWhiteSpace(threadKey) || threadKey.IndexOfAny(['/', '\\']) >= 0 || threadKey.Contains(".."))
            return;

        // Logs name their files after the thread, workers' logs as {agent}_{thread}, in day folders.
        foreach (string root in new[] { Paths.ChatLogs, Paths.ChatLogsDev, Paths.DTILogs, Paths.DreamLogs, Paths.ChatHistory, Paths.ChatHistoryDev })
            DeleteFilesNamed(root, threadKey);

        foreach (string dir in new[] { Path.Combine(Paths.ServerDir("EditHistory"), threadKey), Path.Combine(Paths.ServerDir("Scratchpad"), threadKey) })
            Try(() => { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }, dir);

        // Shared files hold one line or entry per thread: keep everyone else's.
        foreach (string dir in new[] { Paths.ServerDir("Logs/Signals"), Paths.ServerDir("Logs/Signals.devrun"), Paths.DTILogs })
            foreach (string file in Files(dir, "*.jsonl").Where(f => Path.GetFileName(f) is var n && (n == "index.jsonl" || dir.Contains("Signals"))))
                DropLines(file, threadKey);

        Try(() => FeedbackStore.RemoveThread(threadKey), "feedback");
        Try(() => ThreadCommandAllowlist.RemoveThread(threadKey), "command allowlist");
        foreach (string file in Files(Paths.HiddenThreads, "*.json"))
            Try(() =>
            {
                List<string> keys = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(file)) ?? [];
                if (keys.RemoveAll(k => k.Equals(threadKey, StringComparison.OrdinalIgnoreCase)) > 0)
                    File.WriteAllText(file, JsonSerializer.Serialize(keys));
            }, file);

        Shared.Logger.LogInformation("[Thread] ({ThreadKey}) every trace removed; only its memories remain.", threadKey);
    }

    private static void DeleteFilesNamed(string root, string threadKey)
    {
        foreach (string file in Files(root, "*"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (name.Equals(threadKey, StringComparison.OrdinalIgnoreCase) || name.Contains("_" + threadKey, StringComparison.OrdinalIgnoreCase))
                Try(() => File.Delete(file), file);
        }
    }

    private static void DropLines(string file, string threadKey)
    {
        Try(() =>
        {
            string[] lines = File.ReadAllLines(file);
            string[] kept = lines.Where(l => !l.Contains(threadKey, StringComparison.Ordinal)).ToArray();
            if (kept.Length != lines.Length)
                File.WriteAllLines(file, kept);
        }, file);
    }

    private static IEnumerable<string> Files(string dir, string pattern) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories).ToList() : [];

    private static void Try(Action act, string what)
    {
        try { act(); }
        catch (Exception ex) { Shared.Logger.LogWarning("[Thread] couldn't remove {What}: {Err}", what, ex.Message); }
    }
}
