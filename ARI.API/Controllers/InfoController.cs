using System.Text.Json;
using ARI.Common;
using ARI.LLM;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

[Route("api/v1/info")]
[ApiController]
public class InfoController : ControllerBase
{
    // Bump this whenever a breaking change requires clients to update.
    private const string REQUIRED_CLIENT_VERSION = "0.6.0";

    private static LLMModule? Llm => (LLMModule?)Modules.Llm;

    private static int? cachedProtocol;
    private static int? ReadProtocol()
    {
        if (cachedProtocol.HasValue)
            return cachedProtocol;
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "manifest.json");
            if (!System.IO.File.Exists(path))
                return null;
            using JsonDocument doc = JsonDocument.Parse(System.IO.File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("protocol", out JsonElement p) && p.ValueKind == JsonValueKind.Number)
                cachedProtocol = p.GetInt32();
        }
        catch { }
        return cachedProtocol;
    }

    // So the client can say nothing is running rather than let someone type into a composer that can't answer.
    [HttpGet("ready")]
    public IActionResult GetReady()
    {
        IReadOnlyList<Server> servers = Llm?.Servers ?? [];
        return Ok(new
        {
            ready         = servers.Any(s => s.Status == ServerStatus.Online),
            starting      = servers.Any(s => s.Status == ServerStatus.Starting),
            serverCount   = servers.Count,
            protocol      = ReadProtocol(),
            devMode       = Shared.DevMode,   // the chat shows a red chip while this is on
        });
    }

    [HttpGet("version")]
    public async Task<IActionResult> GetVersion()
    {
        await UpdateCheck.EnsureCheckedAsync();
        return Ok(new
        {
            requiredClientVersion = REQUIRED_CLIENT_VERSION,
            serverVersion         = UpdateCheck.ServerVersion,
            latestVersion         = UpdateCheck.LatestVersion,
            serverOutdated        = UpdateCheck.Outdated,
        });
    }
}

// For Docker, a reverse proxy or a monitor: needs no sign-in and says nothing else.
[Route("api/v1/health")]
[ApiController]
public class HealthController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new { status = "ok" });
}
