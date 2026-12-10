using System.Net.WebSockets;

namespace ARI.API.Auth;

// Wraps an accepted socket so every message is sealed with the device's key, and the code using the socket sees plain messages.
// On the wire every message is one binary frame: seal(key, [type byte: 0 text, 1 binary][payload], "ws|openNonce|direction|sequence").
// The open nonce comes from the proof the device sent to open the socket, so frames from one connection can't be moved into another,
// and the sequence numbers stop frames being dropped, reordered or replayed within it. The browser half is in ARI.UI/public/e2ee.js.
public sealed class SealedWebSocket(WebSocket inner, E2ee.Keys keys, string openNonce) : WebSocket
{
    private const int MAX_MESSAGE = 64 * 1024 * 1024;

    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly MemoryStream outgoing = new();
    private long sendSequence, receiveSequence;

    private byte[]? pending;
    private int pendingOffset;
    private WebSocketMessageType pendingType;

    public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
    public override string? CloseStatusDescription => inner.CloseStatusDescription;
    public override WebSocketState State => inner.State;
    public override string? SubProtocol => inner.SubProtocol;

    public override void Abort() => inner.Abort();
    public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => inner.CloseAsync(status, description, ct);
    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => inner.CloseOutputAsync(status, description, ct);
    public override void Dispose()
    {
        inner.Dispose();
        sendLock.Dispose();
    }

    /// ##########################
    ///     Send
    /// ##########################
    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken ct)
    {
        if (messageType == WebSocketMessageType.Close)
        {
            await inner.SendAsync(buffer, messageType, endOfMessage, ct);
            return;
        }
        await sendLock.WaitAsync(ct);
        try
        {
            outgoing.Write(buffer);
            if (!endOfMessage)
                return;
            byte[] plain = new byte[1 + outgoing.Length];
            plain[0] = messageType == WebSocketMessageType.Text ? (byte)0 : (byte)1;
            outgoing.ToArray().CopyTo(plain, 1);
            outgoing.SetLength(0);
            byte[] sealedFrame = E2ee.Seal(keys.ServerToClient, plain, E2ee.SocketAad(openNonce, "s2c", sendSequence++));
            await inner.SendAsync(sealedFrame, WebSocketMessageType.Binary, true, ct);
        }
        finally
        {
            sendLock.Release();
        }
    }
    /// ##########################


    /// ##########################
    ///     Receive
    /// ##########################
    // Reads one whole sealed frame, opens it, then hands the plain message out in as many pieces as the caller's buffer needs.
    // A frame that doesn't open closes the socket: it was tampered with, replayed or reordered.
    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
    {
        if (pending is null)
        {
            using MemoryStream frame = new();
            byte[] chunk = new byte[16 * 1024];
            while (true)
            {
                WebSocketReceiveResult r = await inner.ReceiveAsync(chunk, ct);
                if (r.MessageType == WebSocketMessageType.Close)
                    return r;
                frame.Write(chunk, 0, r.Count);
                if (frame.Length > MAX_MESSAGE)
                {
                    await inner.CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big", CancellationToken.None);
                    return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.MessageTooBig, "message too big");
                }
                if (r.EndOfMessage)
                    break;
            }
            byte[]? plain = E2ee.Open(keys.ClientToServer, frame.ToArray(), E2ee.SocketAad(openNonce, "c2s", receiveSequence++));
            if (plain is null || plain.Length < 1)
            {
                await inner.CloseAsync(WebSocketCloseStatus.PolicyViolation, "message could not be decrypted", CancellationToken.None);
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.PolicyViolation, "message could not be decrypted");
            }
            pending       = plain;
            pendingOffset = 1;
            pendingType   = plain[0] == 0 ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
        }

        int count = Math.Min(buffer.Count, pending.Length - pendingOffset);
        Array.Copy(pending, pendingOffset, buffer.Array!, buffer.Offset, count);
        pendingOffset += count;
        bool end = pendingOffset >= pending.Length;
        WebSocketMessageType type = pendingType;
        if (end)
            pending = null;
        return new WebSocketReceiveResult(count, type, end);
    }
    /// ##########################
}
