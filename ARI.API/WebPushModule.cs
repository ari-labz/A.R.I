using System.Collections.Concurrent;
using System.Text.Json;
using ARI.Common;
using Microsoft.Extensions.Logging;
using WebPush;

namespace ARI.API;

public sealed class WebPushModule : IWebPushModule
{
    // A record saved before UserId existed has 0 and is dropped on load, since nobody can tell whose it was.
    private sealed record StoredSubscription(string Endpoint, string P256dh, string Auth, int UserId = 0, bool IsAdmin = false, string Device = "");
    private sealed record VapidKeys(string PublicKey, string PrivateKey);

    private static readonly JsonSerializerOptions jsonOpts = new() { WriteIndented = true };

    private readonly ILogger<WebPushModule> log;
    private readonly string subsPath;
    private readonly string subject;               // mailto: or https: contact, required by the VAPID spec
    private readonly VapidDetails vapid;
    private readonly WebPushClient client = new();
    private readonly ConcurrentDictionary<string, StoredSubscription> subs = new();
    private readonly object saveLock = new();

    public string VapidPublicKey => vapid.PublicKey;

    public WebPushModule(ILogger<WebPushModule> log, string storageDir, string subject)
    {
        this.log = log;
        this.subject = string.IsNullOrWhiteSpace(subject) ? "mailto:owner@a-r-i.ai" : subject;
        Directory.CreateDirectory(storageDir);
        subsPath = Path.Combine(storageDir, "PushSubscriptions.json");

        VapidKeys keys = LoadOrCreateVapidKeys(Path.Combine(storageDir, "VapidKeys.json"));
        vapid = new VapidDetails(this.subject, keys.PublicKey, keys.PrivateKey);

        List<StoredSubscription> loaded = LoadSubscriptions();
        foreach (StoredSubscription s in loaded.Where(x => x.UserId > 0))
            subs[s.Endpoint] = s;
        if (loaded.Count != subs.Count)
        {
            log.LogWarning("[WebPush] dropped {Count} subscription(s) with no owner — those devices re-subscribe the next time their user signs in.", loaded.Count - subs.Count);
            Save();
        }
        log.LogInformation("[WebPush] ready — {Count} subscription(s) loaded.", subs.Count);
    }

    public void AddSubscription(string endpoint, string p256dh, string auth, int userId, bool isAdmin, string device = "")
    {
        if (string.IsNullOrWhiteSpace(endpoint) || userId <= 0)
            return;
        // Keyed by endpoint, so a different user signing in on the same browser takes the device over.
        subs[endpoint] = new StoredSubscription(endpoint, p256dh, auth, userId, isAdmin, device);
        Save();
        log.LogInformation("[WebPush] subscription registered ({Count} total).", subs.Count);
    }

    public void RemoveSubscription(string endpoint, int userId)
    {
        // Only the device's current owner can remove it.
        if (subs.TryGetValue(endpoint, out StoredSubscription? sub) && sub.UserId == userId && subs.TryRemove(endpoint, out _))
        {
            Save();
            log.LogInformation("[WebPush] subscription removed ({Count} left).", subs.Count);
        }
    }

    public async Task SendPushNotification(string text, string? url = null, string? title = null, string? ownerUserId = null, string? tag = null)
    {
        string id = Guid.NewGuid().ToString("N");
        foreach (KeyValuePair<string, DateTime> old in awaitingShown.Where(a => a.Value < DateTime.UtcNow.AddDays(-1)))
            awaitingShown.TryRemove(old.Key, out _);
        awaitingShown[id] = DateTime.UtcNow;
        string payload = JsonSerializer.Serialize(new
        {
            id,
            sent = Now,
            title = string.IsNullOrWhiteSpace(title) ? "Ari" : title,
            body  = text,
            url,
            tag,
        });
        await Deliver(payload, ownerUserId, KEEP_SECONDS, urgent: true);
    }

    // A phone that was off gets it when it comes back, within a day.
    private const int KEEP_SECONDS = 24 * 3600;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly ConcurrentDictionary<string, DateTime> awaitingShown = new();

    public void Shown(string id)
    {
        if (awaitingShown.TryRemove(id, out DateTime sent))
            log.LogInformation("[WebPush] shown on the device {Seconds:F1}s after it was sent.", (DateTime.UtcNow - sent).TotalSeconds);
    }

    public Task<bool> SendCall(string ownerUserId, string threadKey, string token, string tag, int ringSeconds, string? device = null) =>
        Deliver(JsonSerializer.Serialize(new { type = "call", title = AssistantName.Name, body = $"{AssistantName.Name} is calling", url = $"/?thread={threadKey}&call={token}", token, tag }),
            ownerUserId, ringSeconds, urgent: true, device);

    // A device that registered before it gave a name is left out until it next opens the app.
    public IReadOnlyList<string> DevicesOf(string ownerUserId) =>
        int.TryParse(ownerUserId, out int owner) ? subs.Values.Where(s => s.UserId == owner && s.Device.Length > 0).Select(s => s.Device).Distinct().Order().ToList() : [];

    // Takes a chat's notification off the owner's devices once it has been read somewhere.
    public Task ClearPushNotification(string tag, string? ownerUserId) =>
        Deliver(JsonSerializer.Serialize(new { type = "clear", tag, sent = Now }), ownerUserId, KEEP_SECONDS);

    // Urgent wakes a sleeping phone. Without it Android held replies back until the phone next woke by itself, often many minutes later.
    // Past the time limit the push service drops it.
    private async Task<bool> Deliver(string payload, string? ownerUserId, int withinSeconds, bool urgent = false, string? device = null)
    {
        // A thread with no owner (a public Discord chat, an integration) has nobody to ring.
        StoredSubscription[] targets = int.TryParse(ownerUserId, out int owner)
            ? subs.Values.Where(s => s.UserId == owner && (device is null || s.Device.Equals(device, StringComparison.OrdinalIgnoreCase))).ToArray()
            : [];
        if (targets.Length == 0)
        {
            log.LogInformation("[WebPush] no matching subscription — nothing to notify.");
            return false;
        }

        log.LogInformation("[WebPush] sending to {Count} subscription(s)…", targets.Length);
        List<string> dead = new();
        bool accepted = false;
        Dictionary<string, object> options = new() { ["vapidDetails"] = vapid, ["TTL"] = withinSeconds };
        if (urgent)
            options["headers"] = new Dictionary<string, object> { ["Urgency"] = "high" };
        foreach (StoredSubscription s in targets)
        {
            // The token tells subscriptions apart without dumping the whole endpoint URL.
            string endpointTail = s.Endpoint.Length > 24 ? s.Endpoint[^24..] : s.Endpoint;
            try
            {
                await SendWithRetry(new PushSubscription(s.Endpoint, s.P256dh, s.Auth), payload, options);
                accepted = true;
                // Acceptance is as far as the server can ever confirm; whether the device shows it is out of our hands.
                log.LogInformation("[WebPush] accepted by push service ({Tag}).", endpointTail);
            }
            catch (WebPushException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Gone
                                                            or System.Net.HttpStatusCode.NotFound)
            {
                // 404 or 410: the browser dropped this subscription.
                log.LogWarning("[WebPush] subscription gone ({Tag}, {Status}) — pruning.", endpointTail, ex.StatusCode);
                dead.Add(s.Endpoint);
            }
            catch (Exception ex)
            {
                log.LogWarning("[WebPush] send failed ({Tag}): {Msg}", endpointTail, ex.Message);
            }
        }

        if (dead.Count > 0)
        {
            foreach (string endpoint in dead)
                subs.TryRemove(endpoint, out _);
            Save();
            log.LogInformation("[WebPush] pruned {Count} expired subscription(s).", dead.Count);
        }
        return accepted;
    }

    private static readonly TimeSpan[] retryAfter = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)];

    // A dropped connection or a busy push service lost the notification for good.
    private async Task SendWithRetry(PushSubscription to, string payload, Dictionary<string, object> options)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await client.SendNotificationAsync(to, payload, options);
                return;
            }
            catch (Exception ex) when (attempt < retryAfter.Length && (ex is not WebPushException refused || (int)refused.StatusCode is 429 or >= 500))
            {
                log.LogInformation("[WebPush] sending failed ({Msg}), trying again.", ex.Message);
                await Task.Delay(retryAfter[attempt]);
            }
        }
    }

    /// ##########################
    ///     Persistence
    /// ##########################
    private VapidKeys LoadOrCreateVapidKeys(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                VapidKeys? existing = JsonSerializer.Deserialize<VapidKeys>(File.ReadAllText(path), jsonOpts);
                if (existing is { PublicKey.Length: > 0, PrivateKey.Length: > 0 })
                    return existing;
            }
        }
        catch (Exception ex) { log.LogWarning("[WebPush] could not read VAPID keys ({Msg}); regenerating.", ex.Message); }

        VapidDetails generated = VapidHelper.GenerateVapidKeys();
        VapidKeys keys = new(generated.PublicKey, generated.PrivateKey);
        try { File.WriteAllText(path, JsonSerializer.Serialize(keys, jsonOpts)); }
        catch (Exception ex) { log.LogWarning("[WebPush] could not persist VAPID keys: {Msg}", ex.Message); }
        log.LogInformation("[WebPush] generated a new VAPID keypair.");
        return keys;
    }

    private List<StoredSubscription> LoadSubscriptions()
    {
        try
        {
            if (File.Exists(subsPath))
                return JsonSerializer.Deserialize<List<StoredSubscription>>(File.ReadAllText(subsPath), jsonOpts) ?? new();
        }
        catch (Exception ex) { log.LogWarning("[WebPush] could not read subscriptions ({Msg}).", ex.Message); }
        return new();
    }

    private void Save()
    {
        lock (saveLock)
        {
            try { File.WriteAllText(subsPath, JsonSerializer.Serialize(subs.Values.ToList(), jsonOpts)); }
            catch (Exception ex) { log.LogWarning("[WebPush] could not persist subscriptions: {Msg}", ex.Message); }
        }
    }
    /// ##########################
}
