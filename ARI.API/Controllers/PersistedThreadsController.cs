using Microsoft.AspNetCore.Http;
using ARI.Common;
using ARI.LLM;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

// Whether the feature is on is a setting (persistedThreadsEnabled); this is only the saved data.
[Route("api/v1/admin/persistedThreads")]
[ApiController]
public class PersistedThreadsController : ControllerBase
{
    private LLMModule? Llm => (LLMModule?)Modules.Llm;

    [HttpGet]
    public IActionResult Get()
    {
        (int count, long bytes) = Llm?.PersistedStats() ?? (0, 0);
        return Ok(new { count, bytes });
    }

    [HttpDelete]
    public IActionResult DeleteAll()
    {
        if (Llm is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "ARI is not ready yet." });
        return Ok(new { ok = true, deleted = Llm.DeleteAllPersisted() });
    }
}
