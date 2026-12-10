using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ARI.API.Auth;

// The address decides sign-in lockouts, so forwarded headers are only believed when the server is told it sits behind a proxy.
public static class ClientAddress
{
    public static string Of(HttpContext ctx)
    {
        if (Trusts(ctx))
        {
            // The proxy appends the address it saw, so the last entry is the one it vouches for.
            string? forwarded = ctx.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(forwarded))
                return forwarded.Split(',')[^1].Trim();
        }
        return ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    public static bool IsHttps(HttpContext ctx)
        => ctx.Request.IsHttps
           || (Trusts(ctx) && ctx.Request.Headers["X-Forwarded-Proto"].ToString().Equals("https", StringComparison.OrdinalIgnoreCase));

    // True when the request comes from this machine itself rather than over the network.
    public static bool IsLocal(HttpContext ctx)
        => System.Net.IPAddress.TryParse(Of(ctx), out System.Net.IPAddress? ip) && System.Net.IPAddress.IsLoopback(ip);

    private static bool Trusts(HttpContext ctx)
        => ctx.RequestServices.GetService<APIConfig>()?.TrustForwardedHeaders == true;
}
