using ARI.Common;
using Microsoft.Extensions.Logging;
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
public class E2eeMiddleware(RequestDelegate next)
{
    // M and P are the real method and path of a request sent through the tunnel; they are null for one sent to its own path.
    private record RequestMeta(long T, string? Q, string? Ct, string? M = null, string? P = null);

    // Every sealed request can go here, with its real method and path inside the encryption, so someone watching the
    // connection sees only that this device talked to A·R·I, not which feature or which chat.
    public const string TUNNEL_PATH = "/api/v1/e2ee";

    public async Task InvokeAsync(HttpContext ctx)
    {
        string path = ctx.Request.Path.Value ?? "";
        // An <img> can't carry the device's key, so a plugin icon is let through as it is. AuthMiddleware has already checked the cookie.
        if (IsPlainImage(ctx))
        {
            await next(ctx);
            return;
        }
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
            // A session from before encrypted sign-in: it is signed out, so the device comes back through the encrypted sign-in.
            if (session is not null)
                store.RevokeSession(sessionId);
            AuthCookie.Clear(ctx.Response);
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(new { error = "Sign in again to turn on encryption for this device.", e2eeRequired = true, e2eeSignOut = true });
            return;
        }

        E2ee.Keys keys = E2ee.For(session);
        byte[]? sealedRequest = await ReadEnvelope(ctx);
        // A device that lost its key can still sign itself out, so it can come back through the encrypted sign-in.
        // Someone holding only a stolen cookie can do no more with this than end that session.
        if (sealedRequest is null && HttpMethods.IsPost(ctx.Request.Method) && path.Equals("/api/v1/auth/logout", StringComparison.OrdinalIgnoreCase))
        {
            await next(ctx);
            return;
        }
        if (sealedRequest is null)
        {
            await Refuse(ctx, "This device must encrypt its requests. Reload the app, or sign in again.");
            return;
        }

        bool tunnelled = path.Equals(TUNNEL_PATH, StringComparison.OrdinalIgnoreCase);
        byte[]? plain = E2ee.Open(keys.ClientToServer, sealedRequest, E2ee.RequestAad(tunnelled ? "TUNNEL" : ctx.Request.Method, tunnelled ? TUNNEL_PATH : path));
        if (plain is null || !TrySplit(plain, out RequestMeta? meta, out byte[] body) || meta is null)
        {
            await Refuse(ctx, "This request could not be decrypted. Sign in again on this device.");
            return;
        }
        string requestNonce = E2ee.NonceOf(sealedRequest);
        if (!E2ee.Fresh(sessionId, requestNonce, meta.T))
        {
            await Refuse(ctx, "This request is stale or was already used. Check the device's clock, or reload.", signOut: false);
            return;
        }

        if (tunnelled)
        {
            string realPath = meta.P ?? "";
            if (string.IsNullOrEmpty(meta.M) || !realPath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                || realPath.Equals(TUNNEL_PATH, StringComparison.OrdinalIgnoreCase) || !PlainPath(realPath))
            {
                await Refuse(ctx, "This request could not be decrypted. Sign in again on this device.");
                return;
            }
            ctx.Request.Method = meta.M.ToUpperInvariant();
            ctx.Request.Path   = realPath;
            // The checks AuthMiddleware made were against the tunnel's address; make them again against the real one.
            if (AuthMiddleware.PathRefusal(ctx, ctx.User, store) is { } refusal)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsJsonAsync(new { error = refusal });
                return;
            }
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
    // The two sockets are opened before this middleware runs. A session with a key must prove it holds the key to open one
    // (a fresh sealed envelope for "GET <path>" in the _e2ee query value), and then every frame is sealed by SealedWebSocket.
    // Returns false to refuse; keys and openNonce are null for a session that has no key (a personal access token).
    public static bool SocketAllowed(HttpContext ctx, out E2ee.Keys? keys, out string? openNonce)
    {
        keys = null;
        openNonce = null;
        string? sessionId = ctx.User.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti);
        if (sessionId is null)
            return false;
        if (sessionId.StartsWith(AuthMiddleware.PAT_SESSION_PREFIX, StringComparison.Ordinal))
            return true;
        UserSession? session = ctx.RequestServices.GetRequiredService<UserStore>().GetSession(sessionId);
        if (session?.E2eeKey is null)
            return false;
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
        E2ee.Keys sessionKeys = E2ee.For(session);
        byte[]? plain = E2ee.Open(sessionKeys.ClientToServer, sealedProof, E2ee.RequestAad("GET", ctx.Request.Path.Value ?? ""));
        if (plain is null || !TrySplit(plain, out RequestMeta? meta, out _) || meta is null
            || !E2ee.Fresh(sessionId, E2ee.NonceOf(sealedProof), meta.T))
            return false;
        // The socket's real query (thread key, source) travels inside the proof, so it is sealed too.
        if (!string.IsNullOrEmpty(meta.Q))
            ctx.Request.QueryString = new QueryString(meta.Q.StartsWith('?') ? meta.Q : "?" + meta.Q);
        keys = sessionKeys;
        openNonce = E2ee.NonceOf(sealedProof);
        return true;
    }

    public static System.Net.WebSockets.WebSocket Wrap(System.Net.WebSockets.WebSocket ws, E2ee.Keys? keys, string? openNonce) =>
        keys is null || openNonce is null ? ws : new SealedWebSocket(ws, keys, openNonce);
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

    // Plugin icons are GET images loaded by <img> tags. They hold nothing secret, and a refusal here would sign the device out.
    private static readonly System.Text.RegularExpressions.Regex plainImagePath =
        new(@"^/api/v1/admin/plugins/(catalog/)?[A-Za-z0-9_\-.]+/icon/?$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static bool IsPlainImage(HttpContext ctx) =>
        HttpMethods.IsGet(ctx.Request.Method) && plainImagePath.IsMatch(ctx.Request.Path.Value ?? "");

    // A hidden path must already be in plain, normal form (no empty or dot segments, no escapes), so the admin check
    // and the router can't read it differently.
    private static bool PlainPath(string p) =>
        System.Text.RegularExpressions.Regex.IsMatch(p, @"^(/[A-Za-z0-9_\-~]+(\.[A-Za-z0-9_\-~]+)*)+/?$");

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

    // signOut tells the device its key doesn't match this session, so it should sign out and sign in again;
    // a stale or repeated request is refused without that, since the key itself is fine.
    private static async Task Refuse(HttpContext ctx, string message, bool signOut = true)
    {
        // So a device that keeps getting signed out shows which request did it.
        Shared.Logger.LogWarning("[E2EE] refused {Method} {Path}{SignOut}: {Reason} (client: {Agent})", ctx.Request.Method, ctx.Request.Path.Value,
            signOut ? ", signing the device out" : "", message, ctx.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua[..Math.Min(80, ua.Length)] : "unknown");
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsJsonAsync(new { error = message, e2eeRequired = true, e2eeSignOut = signOut });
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
