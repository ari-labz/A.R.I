using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace ARI.LLM;

internal sealed class UnreadNotifier
{
    private readonly TimeSpan delay;
    private readonly Func<string, bool> hasWatchers;
    private readonly Func<string, (string? OwnerId, string? Text)?> latest;
    private readonly Func<string, string, string?, Task> send;
    private readonly Func<string, string?, Task> clear;
    private readonly ConcurrentDictionary<string, DateTime> unreadSince = new();
    // Chats whose notification is still showing on the owner's devices.
    private readonly ConcurrentDictionary<string, string?> notified = new();

    internal UnreadNotifier(TimeSpan delay, Func<string, bool> hasWatchers, Func<string, (string? OwnerId, string? Text)?> latest, Func<string, string, string?, Task> send, Func<string, string?, Task> clear)
    {
        this.clear = clear;
        this.delay = delay;
        this.hasWatchers = hasWatchers;
        this.latest = latest;
        this.send = send;
    }

    internal void ReplyFinished(string threadKey, string? ownerId)
    {
        // Nobody to ring.
        if (ownerId is null)
            return;
        // They watched it arrive
        if (hasWatchers(threadKey))
        {
            unreadSince.TryRemove(threadKey, out _);
            return;
        }
        DateTime started = DateTime.UtcNow;
        // Already counting from an earlier unread reply.
        if (!unreadSince.TryAdd(threadKey, started))
            return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(delay);
            // Read in the meantime.
            if (!unreadSince.TryGetValue(threadKey, out DateTime since) || since != started)
                return;
            unreadSince.TryRemove(threadKey, out _);
            if (hasWatchers(threadKey) || latest(threadKey) is not { } now || string.IsNullOrWhiteSpace(now.Text))
                return;
            string snippet = Snippet(now.Text);
            // A reply that was only tool use has nothing to say.
            if (snippet.Length > 0)
            {
                await send(threadKey, snippet, now.OwnerId);
                notified[threadKey] = now.OwnerId;
            }
        });
    }

    internal void Read(string threadKey)
    {
        unreadSince.TryRemove(threadKey, out _);
        if (notified.TryRemove(threadKey, out string? owner))
            _ = clear(threadKey, owner);
    }

    // Her words only, as plain text.
    internal static string Snippet(string text)
    {
        string plain = Regex.Replace(text, @"<!--.*?-->", " ", RegexOptions.Singleline);
        // Code fences.
        plain = Regex.Replace(plain, @"```[^\n]*\n?", " ");
        // Links and pictures keep their words.
        plain = Regex.Replace(plain, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
        // Headings, quotes and list bullets.
        plain = Regex.Replace(plain, @"(?m)^\s*(#{1,6}|>|[-*+]|\d+\.)\s+", "");
        // Bold, italics, code and strikethrough.
        plain = Regex.Replace(plain, @"(\*\*|__|\*|`|~~)", "");
        // Any other tag.
        plain = Regex.Replace(plain, @"<[^>]+>", " ");
        string flat = Regex.Replace(plain, @"\s+", " ").Trim();
        return flat.Length <= 160 ? flat : flat[..157].TrimEnd() + "…";
    }
}
