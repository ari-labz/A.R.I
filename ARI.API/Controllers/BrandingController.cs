using ARI.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

[ApiController]
public class BrandingController : ControllerBase
{
    // Public (AuthMiddleware.AnonPaths): the UI needs it before sign-in to style the sidebar logo and show her name.
    [HttpGet("api/v1/branding")]
    public IActionResult State() => Ok(new { sidebarDerived = BrandingStore.SidebarDerived, name = AssistantName.Name, spokenName = AssistantName.SpokenName });

    /// <summary>What the AI is called: Name is how it's written, SpokenName how it's said (the voice wake word).</summary>
    [HttpGet("api/v1/admin/assistant-name")]
    public IActionResult GetName() => Ok(new { name = AssistantName.Name, spokenName = AssistantName.SpokenName,
                                               defaultName = AssistantName.DEFAULT_NAME, defaultSpokenName = AssistantName.DEFAULT_SPOKEN_NAME });

    [HttpPut("api/v1/admin/assistant-name")]
    public IActionResult SetName([FromBody] AssistantNameRequest req)
    {
        if (AssistantName.Set(req?.Name, req?.SpokenName) is { } error) return BadRequest(new { error });
        return GetName();
    }

    [HttpGet("api/v1/admin/branding")]
    public IActionResult List() => Ok(BrandingStore.Slots.Select(s => new
    {
        s.Key, s.Label, s.Used, s.DefaultPath,
        Custom = BrandingStore.Custom(s.Key) is not null,
        Derived = BrandingStore.Resolve(s.Key) is { Derived: true },
        Version = BrandingStore.Version(s.Key)?.Ticks ?? 0,
    }));

    [HttpPut("api/v1/admin/branding/{id}")]
    [RequestSizeLimit(3 * 1024 * 1024)]
    public IActionResult Upload(string id, IFormFile file)
    {
        string slot = id;
        if (BrandingStore.Find(slot) is null)
            return NotFound();
        if (file is null || file.Length == 0) return BadRequest(new { error = "No file provided." });
        using Stream s = file.OpenReadStream();
        string? err = BrandingStore.Save(slot, s);
        return err is null ? Ok(new { ok = true }) : BadRequest(new { error = err });
    }

    [HttpDelete("api/v1/admin/branding/{id}")]
    public IActionResult Reset(string id)
    {
        string slot = id;
        if (BrandingStore.Find(slot) is null)
            return NotFound();
        BrandingStore.Reset(slot);
        return Ok(new { ok = true });
    }
}

public record AssistantNameRequest(string? Name, string? SpokenName);
