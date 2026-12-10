using System.Buffers.Binary;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ARI.API.Auth;

// Runs after AuthMiddleware. A session made by the encrypted sign-in has a key, and then every API call on it must arrive sealed
// with that key and every answer leaves sealed, so a stolen cookie or token is useless without the device's key.
// Controllers never see any of this: they get the plain request and write a plain response.
//
// Request:  body (or the X-ARI-E2EE-Env header / _e2ee query value when there is no body) =
//           seal(c2s, [u32 metaLength][meta JSON {t, q, ct}][body], "req|METHOD|path")
// Response: seal(s2c, [u32 metaLength][meta JSON {ct}][body], "res|requestNonce"), or for event streams one sealed
//           "data:" line per event, sealed with "sse|requestNonce|sequence".
public partial class E2eeMiddleware(RequestDelegate next)
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^/api/v1/projects/[^/]+/sync/[a-z]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex DesktopSyncPath();

    private record RequestMeta(long T, string? Q, string? Ct);

    public async Task InvokeAsync(HttpContext ctx)
    {
        string path = ctx.Request.Path.Value ?? "";
        string? sessionId = ctx.User.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti);
        if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) || sessionId is null
            || sessionId.StartsWith(AuthMiddleware.PAT_SESSION_PREFIX, StringComparison.Ordinal))
        {
            await next(ctx);
            return;
        }

        UserStore store = ctx.RequestServices.GetRequiredService<UserStore>();
        UserSession? session = store.GetSession(sessionId);
        if (session?.E2eeKey is null)
        {
            await next(ctx);
            return;
        }

        E2ee.Keys keys = E2ee.For(session);
        byte[]? sealedRequest = await ReadEnvelope(ctx);
        if (sealedRequest is null && session.IsDesktop && DesktopSyncPath().IsMatch(path))
        {
            // Known gap: the Desktop app's project sync runs in its main process, which can't reach the key kept in the window.
            await next(ctx);
            return;
        }
        if (sealedRequest is null)
        {
            await Refuse(ctx, "This device must encrypt its requests. Reload the app, or sign in again.");
            return;
        }

        byte[]? plain = E2ee.Open(keys.ClientToServer, sealedRequest, E2ee.RequestAad(ctx.Request.Method, path));
        if (plain is null || !TrySplit(plain, out RequestMeta? meta, out byte[] body) || meta is null)
        {
            await Refuse(ctx, "This request could not be decrypted. Sign in again on this device.");
            return;
        }
        string requestNonce = E2ee.NonceOf(sealedRequest);
        if (!E2ee.Fresh(sessionId, requestNonce, meta.T))
        {
            await Refuse(ctx, "This request is stale or was already used. Check the device's clock, or reload.");
            return;
        }

        ctx.Request.QueryString   = string.IsNullOrEmpty(meta.Q) ? QueryString.Empty : new QueryString(meta.Q.StartsWith('?') ? meta.Q : "?" + meta.Q);
        ctx.Request.Body          = new MemoryStream(body);
        ctx.Request.ContentLength = body.Length;
        ctx.Request.ContentType   = meta.Ct;
        ctx.Request.Headers.Remove(E2ee.ENV_HEADER);

        Stream original = ctx.Response.Body;
        SealingResponseStream sealing = new(ctx, original, keys.ServerToClient, requestNonce);
        ctx.Response.Body = sealing;
        ctx.Response.OnStarting(() => { sealing.DecideOnStart(); return Task.CompletedTask; });
        try
        {
            await next(ctx);
            await sealing.CompleteAsync();
        }
        finally
        {
            ctx.Response.Body = original;
        }
    }

    /// ##########################
    ///     WebSockets
    /// ##########################
    // The two sockets are opened before this middleware runs and their frames are not sealed yet (a known gap), but a session
    // with a key must still prove it holds the key to open one, so a stolen cookie can't. The proof is a fresh sealed envelope
    // for "GET <path>" in the _e2ee query value.
    public static bool SocketAllowed(HttpContext ctx)
    {
        string? sessionId = ctx.User.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti);
        if (sessionId is null || sessionId.StartsWith(AuthMiddleware.PAT_SESSION_PREFIX, StringComparison.Ordinal))
            return true;
        UserSession? session = ctx.RequestServices.GetRequiredService<UserStore>().GetSession(sessionId);
        if (session?.E2eeKey is null)
            return true;
        string raw = ctx.Request.Query[E2ee.QUERY_PARAM].ToString();
        if (raw.Length == 0)
            return false;
        byte[] sealedProof;
        try
        {
            sealedProof = Convert.FromBase64String(raw.Replace('-', '+').Replace('_', '/').PadRight((raw.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException)
        {
            return false;
        }
        byte[]? plain = E2ee.Open(E2ee.For(session).ClientToServer, sealedProof, E2ee.RequestAad("GET", ctx.Request.Path.Value ?? ""));
        return plain is not null && TrySplit(plain, out RequestMeta? meta, out _) && meta is not null
            && E2ee.Fresh(sessionId, E2ee.NonceOf(sealedProof), meta.T);
    }
    /// ##########################


    /// ##########################
    ///     Request
    /// ##########################
    private static async Task<byte[]?> ReadEnvelope(HttpContext ctx)
    {
        if (ctx.Request.Headers[E2ee.HEADER].ToString() == "1")
        {
            using MemoryStream ms = new();
            await ctx.Request.Body.CopyToAsync(ms);
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        string? small = ctx.Request.Headers[E2ee.ENV_HEADER].ToString() is { Length: > 0 } h ? h
                      : ctx.Request.Query[E2ee.QUERY_PARAM].ToString() is { Length: > 0 } q ? q : null;
        if (small is null)
            return null;
        try
        {
            return Convert.FromBase64String(small.Replace('-', '+').Replace('_', '/').PadRight((small.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool TrySplit(byte[] plain, out RequestMeta? meta, out byte[] body)
    {
        meta = null;
        body = [];
        if (plain.Length < 4)
            return false;
        int metaLength = (int)BinaryPrimitives.ReadUInt32BigEndian(plain);
        if (metaLength < 0 || 4 + metaLength > plain.Length)
            return false;
        try
        {
            meta = JsonSerializer.Deserialize<RequestMeta>(plain.AsSpan(4, metaLength), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return false;
        }
        body = plain[(4 + metaLength)..];
        return true;
    }

    private static async Task Refuse(HttpContext ctx, string message)
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsJsonAsync(new { error = message, e2eeRequired = true });
    }
    /// ##########################


    /// ##########################
    ///     Response
    /// ##########################
    // Buffers an ordinary response and seals it whole at the end; seals an event stream event by event as it is written.
    private sealed class SealingResponseStream(HttpContext ctx, Stream inner, byte[] key, string requestNonce) : Stream
    {
        private enum Mode { Undecided, Buffer, Stream }

        private Mode mode = Mode.Undecided;
        private readonly MemoryStream buffer = new();
        private long sequence;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();

        private bool IsEventStream => ctx.Response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;

        // Headers are about to go out: only an event stream starts before the end, so that is the case to mark.
        public void DecideOnStart()
        {
            if (mode == Mode.Undecided)
                mode = IsEventStream ? Mode.Stream : Mode.Buffer;
            if (mode == Mode.Stream)
            {
                ctx.Response.Headers[E2ee.HEADER] = "sse";
                ctx.Response.ContentLength = null;
            }
        }

        private void Decide()
        {
            if (mode == Mode.Undecided)
                mode = IsEventStream ? Mode.Stream : Mode.Buffer;
        }

        public override void Write(byte[] b, int o, int c) => WriteAsync(b, o, c).GetAwaiter().GetResult();
        public override void Flush() => FlushAsync().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) => WriteAsync(b.AsMemory(o, c), ct).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Decide();
            buffer.Write(data.Span);
            if (mode == Mode.Stream)
                await EmitCompleteEvents(final: false, ct);
        }

        public override async Task FlushAsync(CancellationToken ct)
        {
            Decide();
            if (mode == Mode.Stream)
            {
                await EmitCompleteEvents(final: false, ct);
                await inner.FlushAsync(ct);
            }
        }

        // Events end with a blank line. Each one is sealed whole and sent as a single data line.
        private async Task EmitCompleteEvents(bool final, CancellationToken ct)
        {
            if (!ctx.Response.HasStarted)
                await ctx.Response.StartAsync(ct);
            byte[] all = buffer.ToArray();
            int start = 0;
            while (true)
            {
                int end = IndexOfBlankLine(all, start, out int sepLength);
                if (end < 0)
                    break;
                await EmitEvent(all.AsMemory(start, end - start + sepLength), ct);
                start = end + sepLength;
            }
            if (final && start < all.Length)
            {
                await EmitEvent(all.AsMemory(start), ct);
                start = all.Length;
            }
            buffer.SetLength(0);
            buffer.Write(all, start, all.Length - start);
        }

        private async Task EmitEvent(ReadOnlyMemory<byte> evt, CancellationToken ct)
        {
            byte[] sealedEvent = E2ee.Seal(key, evt.ToArray(), E2ee.StreamAad(requestNonce, sequence++));
            await inner.WriteAsync(Encoding.ASCII.GetBytes("data: " + Convert.ToBase64String(sealedEvent) + "\n\n"), ct);
            await inner.FlushAsync(ct);
        }

        private static int IndexOfBlankLine(byte[] data, int from, out int sepLength)
        {
            for (int i = from; i + 1 < data.Length; i++)
            {
                if (data[i] == '\n' && data[i + 1] == '\n')
                {
                    sepLength = 2;
                    return i;
                }
                if (i + 3 < data.Length && data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    sepLength = 4;
                    return i;
                }
            }
            sepLength = 0;
            return -1;
        }

        public async Task CompleteAsync()
        {
            Decide();
            if (mode == Mode.Stream)
            {
                await EmitCompleteEvents(final: true, ctx.RequestAborted);
                return;
            }

            int status = ctx.Response.StatusCode;
            if (status is StatusCodes.Status204NoContent or StatusCodes.Status304NotModified || HttpMethods.IsHead(ctx.Request.Method) || ctx.Response.HasStarted)
                return;

            byte[] meta = JsonSerializer.SerializeToUtf8Bytes(new { ct = ctx.Response.ContentType });
            byte[] plain = new byte[4 + meta.Length + buffer.Length];
            BinaryPrimitives.WriteUInt32BigEndian(plain, (uint)meta.Length);
            meta.CopyTo(plain, 4);
            buffer.ToArray().CopyTo(plain, 4 + meta.Length);

            byte[] sealedBody = E2ee.Seal(key, plain, E2ee.ResponseAad(requestNonce));
            ctx.Response.Headers[E2ee.HEADER] = "1";
            ctx.Response.ContentType   = "application/octet-stream";
            ctx.Response.ContentLength = sealedBody.Length;
            await inner.WriteAsync(sealedBody, ctx.RequestAborted);
        }
    }
    /// ##########################
}
