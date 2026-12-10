using System.Security.Claims;
using ARI.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ARI.API.Auth;

public class AuthMiddleware(RequestDelegate next, ILogger<AuthMiddleware> log)
{
    private static readonly HashSet<string> anonPaths =
    [
        "/api/v1/auth/login",
        "/api/v1/auth/srp/start",
        "/api/v1/auth/srp/finish",
        "/api/v1/health",
        "/api/v1/theme",
        "/api/v1/branding",
        "/api/v1/setup/status",
        "/api/v1/setup/account",
    ];

    // Everything under the admin prefix is admin-only by where it lives, so a new admin route can't be left unprotected by forgetting a list.
    internal const string ADMIN_PREFIX = "/api/v1/admin/";

    internal static bool IsAdminOnly(string path)
        => path.StartsWith(ADMIN_PREFIX, StringComparison.OrdinalIgnoreCase);

    public async Task InvokeAsync(HttpContext ctx)
    {
        UserStore store   = ctx.RequestServices.GetRequiredService<UserStore>();
        AuthService auth  = ctx.RequestServices.GetRequiredService<AuthService>();

        string ip = ClientAddress.Of(ctx);

        // A page on another site or port must not be able to make a signed-in browser change things.
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && !HttpMethods.IsOptions(ctx.Request.Method)
            && ctx.Request.Headers.Origin.ToString() is { Length: > 0 } origin
            && (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? originUri) || !originUri.Authority.Equals(ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
        {
            await Deny(ctx, StatusCodes.Status403Forbidden, "Cross-site requests are not allowed.");
            return;
        }

        // Blocked addresses get a silent 403 before any logic runs.
        if (store.IsBlocked(ip))
        {
            log.LogWarning("Blocked request from {Ip}", ip);
            await Deny(ctx, StatusCodes.Status403Forbidden, "Too many failed sign-in attempts from this address. Try again later, or ask an admin to unblock it.");
            return;
        }

        if (!anonPaths.Contains(ctx.Request.Path.Value ?? ""))
        {
            string? token = ExtractBearer(ctx);
            if (token is null)
            {
                await Unauthenticated(ctx);
                return;
            }

            ClaimsPrincipal? principal = ResolvePrincipal(token, store, auth);
            if (principal is null)
            {
                await Unauthenticated(ctx);
                return;
            }

            string? sessionId = principal.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti);
            if (sessionId is null || (!sessionId.StartsWith(PAT_SESSION_PREFIX, StringComparison.Ordinal) && store.GetSession(sessionId) is null))
            {
                await Unauthenticated(ctx);
                return;
            }

            ctx.User = principal;
            store.TouchSession(sessionId);

            string? subStr = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (int.TryParse(subStr, out int userId))
                store.TouchLastActive(userId);

            string path = ctx.Request.Path.Value ?? "";

            // A temporary password must be replaced first: only reading who you are, changing it and signing out work until then.
            if (int.TryParse(subStr, out int mustId) && store.GetById(mustId)?.MustChangePassword == true
                && !(path.Equals("/api/v1/me", StringComparison.OrdinalIgnoreCase) && (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsPatch(ctx.Request.Method)))
                && !path.Equals("/api/v1/auth/logout", StringComparison.OrdinalIgnoreCase))
            {
                await Deny(ctx, StatusCodes.Status403Forbidden, "Change your temporary password first.");
                return;
            }

            if (IsAdminOnly(path))
            {
                if (!principal.IsAdmin())
                {
                    await Deny(ctx, StatusCodes.Status403Forbidden, "Only an admin can do this.");
                    return;
                }
            }
        }

        await next(ctx);
    }

    public const string PAT_PREFIX = "ari_pat_";
    public const string PAT_SESSION_PREFIX = "pat:";

    public static string HashToken(string token) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    // A personal token carries its owner's permissions as they are now: the role is read fresh, so a demoted owner's tokens are demoted too.
    private static ClaimsPrincipal? ResolvePrincipal(string token, UserStore store, AuthService auth)
    {
        if (!token.StartsWith(PAT_PREFIX, StringComparison.Ordinal))
            return auth.ValidateToken(token);

        PersonalToken? pat = store.FindTokenByHash(HashToken(token));
        if (pat is null || store.GetById(pat.UserId) is not { } owner)
            return null;
        store.TouchToken(pat.Id, pat.LastUsedAt);
        return new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Sub, owner.Id.ToString()),
            new Claim(ClaimTypes.NameIdentifier,                                   owner.Id.ToString()),
            new Claim(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti, PAT_SESSION_PREFIX + pat.Id),
            new Claim(ClaimTypes.Name,                                             owner.Username),
            new Claim(ClaimTypes.Role,                                             owner.Role.ToString()),
            new Claim("displayName",                                               owner.DisplayName),
            new Claim("mustChangePassword",                                        owner.MustChangePassword ? "true" : "false"),
        ], "PersonalToken"));
    }

    public static bool UsedPersonalToken(ClaimsPrincipal user)
        => user.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti)?.StartsWith(PAT_SESSION_PREFIX, StringComparison.Ordinal) == true;

    // Signing out when already signed out isn't an error: it just clears the cookie.
    private static async Task Unauthenticated(HttpContext ctx)
    {
        if (HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Path.Equals("/api/v1/auth/logout", StringComparison.OrdinalIgnoreCase))
        {
            AuthCookie.Clear(ctx.Response);
            await ctx.Response.WriteAsJsonAsync(new { ok = true });
            return;
        }
        await Deny(ctx, StatusCodes.Status401Unauthorized, "Sign in first.");
    }

    private static async Task Deny(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(new { error = message });
    }

    private static string? ExtractBearer(HttpContext ctx)
    {
        string? header = ctx.Request.Headers.Authorization;
        if (header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return header["Bearer ".Length..].Trim();
        // EventSource, WebSocket, images and downloads can't set headers, so they use the cookie; the token is never accepted in the address, which ends up in logs.
        string? cookieToken = ctx.Request.Cookies[AuthCookie.NAME];
        if (!string.IsNullOrEmpty(cookieToken))
            return cookieToken;
        return null;
    }

    // For the raw WebSocket handlers, which run before this middleware and must authenticate before accepting the upgrade.
    public static ClaimsPrincipal? Authenticate(HttpContext ctx, UserStore store, AuthService auth)
    {
        string ip = ClientAddress.Of(ctx);
        if (store.IsBlocked(ip))
            return null;

        string? token = ExtractBearer(ctx);
        if (token is null)
            return null;

        ClaimsPrincipal? principal = ResolvePrincipal(token, store, auth);
        if (principal is null)
            return null;

        string? sessionId = principal.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti);
        if (sessionId is null || (!sessionId.StartsWith(PAT_SESSION_PREFIX, StringComparison.Ordinal) && store.GetSession(sessionId) is null))
            return null;

        // Same rule as the REST routes: a temporary password has to be replaced first.
        if (int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out int mustId) && store.GetById(mustId)?.MustChangePassword == true)
            return null;

        store.TouchSession(sessionId);

        string? subStr = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (int.TryParse(subStr, out int userId))
            store.TouchLastActive(userId);

        return principal;
    }
}
