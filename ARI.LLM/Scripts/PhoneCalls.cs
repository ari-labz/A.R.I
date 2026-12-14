using System.Collections.Concurrent;
using System.Security.Cryptography;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

public enum CallState { Waiting, Ringing, Answered, Declined, Missed, Failed }

/// <summary>One "Ari is calling": rings every open window and device of its owner until someone picks up or time runs out.</summary>
public sealed class PhoneCall
{
    // Handed only to the owner's devices, so a locked phone can report back without signing in.
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    public required string ThreadKey { get; init; }
    public required string OwnerId { get; init; }
    // What she says when they pick up, or leaves behind when they don't.
    public string Opener { get; init; } = "";
    public bool IsTest { get; init; }
    // Null rings everything they have.
    public string? Device { get; init; }
    public DateTime StartedAt { get; internal set; } = DateTime.UtcNow;

    // A device said it is showing the call; until then only Google or Apple has accepted it.
    public DateTime? ShownAt { get; internal set; }
    public CallState State { get; internal set; } = CallState.Ringing;
    internal bool Delivered { get; set; }
    internal bool OpenerTaken { get; set; }
    internal TaskCompletionSource<CallState> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Shown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class PhoneCalls(Action<AppEvent> broadcast, Func<string, string, Task> leaveMessage, ILogger logger, Action<PhoneCall>? ringing = null)
{
    public const int RING_SECONDS = 45;
    // With no word from any device by then, the notification is sent again.
    private static readonly TimeSpan resendAfter = TimeSpan.FromSeconds(10);
    // Long enough for a device that was told late to learn it ended, and for the app to open after answering.
    private static readonly TimeSpan keepFor = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, PhoneCall> calls = new();

    public PhoneCall? Find(string token) => calls.GetValueOrDefault(token);
    public PhoneCall? RingingFor(string ownerId) => calls.Values.FirstOrDefault(c => c.OwnerId == ownerId && (c.State is CallState.Ringing or CallState.Waiting));

    /// <summary>Starts ringing. Null when that person is already being rung.</summary>
    public PhoneCall? Start(string threadKey, string ownerId, string opener, bool isTest = false, int delaySeconds = 0, string? device = null)
    {
        PhoneCall call = new() { ThreadKey = threadKey, OwnerId = ownerId, Opener = opener, IsTest = isTest, Device = device, State = delaySeconds > 0 ? CallState.Waiting : CallState.Ringing };
        lock (calls)
        {
            if (RingingFor(ownerId) is not null)
                return null;
            calls[call.Token] = call;
        }
        _ = Task.Run(() => Ring(call, delaySeconds));
        return call;
    }

    /// <summary>What a device says happened. False when the call is already over.</summary>
    public bool Report(string token, string state)
    {
        if (Find(token) is not { State: CallState.Ringing } call)
            return false;
        switch (state)
        {
            case "shown":
                call.ShownAt ??= DateTime.UtcNow;
                call.Shown.TrySetResult();
                return true;
            case "answered": return Finish(call, CallState.Answered);
            case "declined": return Finish(call, CallState.Declined);
            default:         return false;
        }
    }

    /// <summary>Her first words for a call just picked up in this conversation, once.</summary>
    internal string? TakeOpener(string threadKey)
    {
        PhoneCall? call = calls.Values.FirstOrDefault(c => c.ThreadKey == threadKey && c.State == CallState.Answered && !c.OpenerTaken);
        if (call is null)
            return null;
        call.OpenerTaken = true;
        return call.Opener.Length > 0 ? call.Opener : null;
    }

    private static bool Finish(PhoneCall call, CallState state)
    {
        lock (call)
        {
            if (call.State != CallState.Ringing)
                return false;
            call.State = state;
        }
        call.Shown.TrySetResult();
        call.Ended.TrySetResult(state);
        return true;
    }

    private async Task Ring(PhoneCall call, int delaySeconds)
    {
        try
        {
            if (delaySeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
                call.StartedAt = DateTime.UtcNow;
                call.State = CallState.Ringing;
            }
            ringing?.Invoke(call);
            // An open window can't say which device it is on, so for one device only its own notification rings.
            if (call.Device is null)
                broadcast(new AppEvent("incomingCall", call.ThreadKey, call.Token) { OwnerId = call.OwnerId });
            call.Delivered = await Push(call);
            Task end = Task.WhenAny(call.Ended.Task, Task.Delay(TimeSpan.FromSeconds(RING_SECONDS)));
            if (await Task.WhenAny(call.Shown.Task, end, Task.Delay(resendAfter)) != call.Shown.Task && call.State == CallState.Ringing)
            {
                logger.LogInformation("[Call] ({Thread}) no device has shown the call after {Sec:0}s; sending it again.", call.ThreadKey, resendAfter.TotalSeconds);
                call.Delivered |= await Push(call);
            }
            await end;
            Finish(call, CallState.Missed);

            logger.LogInformation("[Call] ({Thread}) {State} after {Sec:F0}s ({Shown}).", call.ThreadKey, call.State, (DateTime.UtcNow - call.StartedAt).TotalSeconds,
                call.ShownAt is { } at ? $"first shown after {(at - call.StartedAt).TotalSeconds:F1}s" : call.Delivered ? "sent, never confirmed as shown" : "no device to send to");
            // Stops it ringing everywhere else.
            broadcast(new AppEvent("callEnded", call.ThreadKey, call.Token) { OwnerId = call.OwnerId });
            if (Modules.WebPush is { } push)
            {
                if (call.State == CallState.Missed)
                    await push.SendPushNotification(call.IsTest ? "Test call missed" : "Missed call from Ari", $"/?thread={call.ThreadKey}", AssistantName.Name, call.OwnerId, Tag(call));
                else if (call.State is CallState.Answered or CallState.Declined)
                    await push.ClearPushNotification(Tag(call), call.OwnerId);
            }
            if (!call.IsTest && call.Opener.Length > 0)
                await leaveMessage(call.ThreadKey, call.Opener);
        }
        catch (Exception ex)
        {
            Finish(call, CallState.Failed);
            logger.LogWarning(ex, "[Call] ({Thread}) ringing failed: {Error}", call.ThreadKey, ex.Message);
        }
        finally
        {
            await Task.Delay(keepFor);
            calls.TryRemove(call.Token, out _);
        }
    }

    private static string Tag(PhoneCall call) => $"call-{call.Token[..12]}";

    private static async Task<bool> Push(PhoneCall call)
    {
        int left = RING_SECONDS - (int)(DateTime.UtcNow - call.StartedAt).TotalSeconds;
        return Modules.WebPush is { } push && left > 0 && await push.SendCall(call.OwnerId, call.ThreadKey, call.Token, Tag(call), left, call.Device);
    }
}
