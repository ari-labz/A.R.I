using ARI.API.Auth;
using ARI.Common;
using ARI.LLM;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

// Admin only: the commands run on the admin's own machine.
[Route("api/v1/admin/commandAllowlist")]
[ApiController]
public class CommandAllowlistController : ControllerBase
{
    public sealed record AllowlistBody(List<string>? Commands);
    public sealed record CheckBody(string? Command);

    [HttpGet]
    public IActionResult Get()
        => Ok(new { commands = CommandAllowlistStore.Get() });

    // Keys that must never be stored (a bare "git", "sudo") are dropped.
    [HttpPut]
    public IActionResult Put([FromBody] AllowlistBody? body)
        => Ok(new { commands = CommandAllowlistStore.Set((body?.Commands ?? new()).Select(c => (c ?? "").Trim()).Where(CommandPolicy.StorableKey)) });

    // The desktop app asks this before running a command, so read-only and allowlisted commands never prompt.
    [HttpPost("check")]
    public IActionResult Check([FromBody] CheckBody? body)
    {
        string command = body?.Command ?? "";
        List<CommandSegment> needing = CommandPolicy.NeedingDecision(command, CommandAllowlistStore.Get());
        return Ok(new { segments = needing.Select(s => new { text = s.Text, key = s.Key, tier = s.Tier.ToString().ToLowerInvariant(), reason = s.Reason }) });
    }
}
