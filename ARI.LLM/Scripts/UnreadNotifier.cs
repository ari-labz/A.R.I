using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace ARI.LLM;

// Tells the owner's devices about a reply nobody has seen. Only a device saying "seen" counts (POST /threads/{id}/seen): an open connection
// doesn't, because a phone that has just been locked, or a computer left on that chat, keeps one with nobody looking.
internal sealed class UnreadNotifier
{
    // A device may say so just before the server has noticed the reply is finished.
    private static readonly TimeSpan seenEarly = TimeSpan.FromSeconds(2);

    private readonly TimeSpan delay;
    private readonly Func<string, (string? OwnerId, string? Text)?> latest;
    private readonly Func<string, string, string?, Task> send;
    private readonly Func<string, string?, Task> clear;
    private readonly ConcurrentDictionary<string, DateTime> unreadSince = new();
    private readonly ConcurrentDictionary<string, DateTime> lastSeen = new();
    // Chats whose notification is still showing on the owner's devices.
    private readonly ConcurrentDictionary<string, string?> notified = new();

    internal UnreadNotifier(TimeSpan delay, Func<string, (string? OwnerId, string? Text)?> latest, Func<string, string, string?, Task> send, Func<string, string?, Task> clear)
    {
        this.clear = clear;
        this.delay = delay;
        this.latest = latest;
        this.send = send;
    }

    internal void ReplyFinished(string threadKey, string? ownerId)
    {
        // Nobody to ring.
        if (ownerId is null)
            return;
        DateTime started = DateTime.UtcNow;
        // They watched it arrive.
        if (lastSeen.TryGetValue(threadKey, out DateTime seen) && seen >= started - seenEarly)
            return;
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
            if (latest(threadKey) is not { } now || string.IsNullOrWhiteSpace(now.Text))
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
        lastSeen[threadKey] = DateTime.UtcNow;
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
