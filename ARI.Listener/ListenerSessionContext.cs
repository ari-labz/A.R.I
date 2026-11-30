namespace ARI.Listener;

public sealed record ListenerSessionContext(
    string  Source,          // "web" | "client" | "discord"
    string  ThreadKey,
    string? UserId    = null,
    string? ChannelId = null);
