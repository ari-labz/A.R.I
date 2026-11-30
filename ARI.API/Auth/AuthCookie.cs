using Microsoft.AspNetCore.Http;

namespace ARI.API.Auth;

// The header token dies with the tab; this cookie is what keeps a person signed in when they come back.
public static class AuthCookie
{
    public const string NAME = "ari_session";

    public static void Set(HttpResponse response, string token, bool isDesktop, bool isHttps)
    {
        response.Cookies.Append(NAME, token, new CookieOptions
        {
            HttpOnly = true,
            Secure   = isHttps,
            SameSite = SameSiteMode.Lax,
            Path     = "/",
            Expires  = DateTimeOffset.UtcNow.Add(AuthService.TokenLifetime(isDesktop)),
        });
    }

    public static void Clear(HttpResponse response) =>
        response.Cookies.Delete(NAME, new CookieOptions { Path = "/" });
}
