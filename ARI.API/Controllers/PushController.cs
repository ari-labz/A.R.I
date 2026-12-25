using Microsoft.AspNetCore.Http;
using ARI.API.Auth;
using System.Security.Claims;
using ARI.Common;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

[Route("api/v1/push")]
[ApiController]
public class PushController : ControllerBase
{
    private static IWebPushModule? Push => Modules.WebPush;

    public sealed record SubscriptionKeys(string P256dh, string Auth);
    public sealed record SubscribeRequest(string Endpoint, SubscriptionKeys Keys, string? Device = null);
    public sealed record UnsubscribeRequest(string Endpoint);

    [HttpGet("key")]
    public IActionResult GetVapidPublicKey()
    {
        if (Push is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Push is not ready yet.");
        return Ok(new { publicKey = Push.VapidPublicKey });
    }

    private static readonly string[] pushHosts = ["fcm.googleapis.com", "updates.push.services.mozilla.com", "push.apple.com", "notify.windows.com", "push.services.mozilla.com"];

    private static bool IsPushServiceHost(string host)
        => pushHosts.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    [HttpPost("subscriptions")]
    public IActionResult Subscribe([FromBody] SubscribeRequest req)
    {
        if (Push is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Push is not ready yet.");
        if (string.IsNullOrWhiteSpace(req.Endpoint) || req.Keys is null
            || string.IsNullOrWhiteSpace(req.Keys.P256dh) || string.IsNullOrWhiteSpace(req.Keys.Auth))
            return BadRequest("Missing endpoint or keys.");

        // The server will send requests to this address, so it must be a real push service, never one inside the network.
        if (!Uri.TryCreate(req.Endpoint, UriKind.Absolute, out Uri? endpoint) || endpoint.Scheme != Uri.UriSchemeHttps || !IsPushServiceHost(endpoint.Host))
            return BadRequest(new { error = "That is not a browser push service address." });

        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            return Unauthorized();
        Push.AddSubscription(req.Endpoint, req.Keys.P256dh, req.Keys.Auth, userId, User.IsAdmin(), req.Device is { Length: <= 40 } device ? device.Trim() : "");
        return Ok(new { ok = true });
    }

    public sealed record ShownRequest(string Id);

    // No sign-in: it comes from the service worker, which can't encrypt. The id is random and only says that a notification arrived.
    [HttpPost("shown")]
    public IActionResult Shown([FromBody] ShownRequest req)
    {
        Push?.Shown(req.Id ?? "");
        return Ok(new { ok = true });
    }

    [HttpDelete("subscriptions")]
    public IActionResult Unsubscribe([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] UnsubscribeRequest? body, [FromQuery] string? endpoint = null)
    {
        // Some proxies drop a body on DELETE, so ?endpoint= works too.
        UnsubscribeRequest req = new(body?.Endpoint ?? endpoint ?? "");
        if (Push is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Push is not ready yet.");
        if (int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId) && !string.IsNullOrWhiteSpace(req.Endpoint))
            Push.RemoveSubscription(req.Endpoint, userId);
        return Ok(new { ok = true });
    }
}
