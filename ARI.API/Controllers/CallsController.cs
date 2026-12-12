using System.Security.Claims;
using ARI.API.Auth;
using ARI.Common;
using ARI.LLM;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

[Route("api/v1/calls")]
[ApiController]
public class CallsController : ControllerBase
{
    public const string STATE_PATH = "/api/v1/calls/state";

    private static LLMModule? Llm => (LLMModule?)Modules.Llm;

    public sealed record StateReport(string Token, string State);

    // Called by a locked phone's notification handler, which has no sign-in or key to use. The call's own secret, sent only
    // to the owner's devices, is what allows it, and all it can do is say the call was shown, answered or declined.
    [HttpPost("state")]
    public IActionResult Report([FromBody] StateReport report)
    {
        if (Llm is null || string.IsNullOrEmpty(report.Token))
            return NotFound();
        return Llm.Calls.Report(report.Token, report.State) ? Ok(new { ok = true }) : NotFound();
    }

    [HttpPost("test")]
    public IActionResult Test([FromQuery(Name = "in")] int delaySeconds = 0)
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Ari isn't ready yet." });
        if (User.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } userId)
            return Unauthorized();
        PhoneCall? call = Llm.StartTestCall(userId, User.IsAdmin(), Math.Clamp(delaySeconds, 0, 60));
        return call is null ? Conflict(new { error = "A call is already ringing." }) : Ok(new { token = call.Token });
    }

    [HttpGet("{token}")]
    public IActionResult Get(string token)
    {
        if (Llm?.Calls.Find(token) is not { } call || call.OwnerId != User.FindFirstValue(ClaimTypes.NameIdentifier))
            return NotFound();
        return Ok(new
        {
            state = call.State.ToString().ToLowerInvariant(),
            threadKey = call.ThreadKey,
            shownAfterSeconds = call.ShownAt is { } at ? Math.Round((at - call.StartedAt).TotalSeconds, 1) : (double?)null,
            secondsLeft = Math.Max(0, PhoneCalls.RING_SECONDS - (int)(DateTime.UtcNow - call.StartedAt).TotalSeconds),
        });
    }
}
