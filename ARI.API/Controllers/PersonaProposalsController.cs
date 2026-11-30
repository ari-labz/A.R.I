using ARI.Common;
using ARI.LLM;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

// Ari can propose a change to how she carries herself, but only an approval here ever writes Persona.md.
[Route("api/v1/admin/personaProposals")]
[ApiController]
public class PersonaProposalsController : ControllerBase
{
    private LLMModule? Llm => (LLMModule?)Modules.Llm;

    [HttpGet("{id}")]
    public IActionResult Get(string id)
        => PersonaProposalStore.Find(id) is { } p ? Ok(p) : NotFound();

    // Every thread rebuilds its system prompt from the file on its next turn, so the new persona is live at once.
    [HttpPost("{id}/approve")]
    public IActionResult Approve(string id)
    {
        (bool ok, string message) = PersonaProposalStore.Approve(id);
        if (ok)
            Refresh(id);
        return ok ? Ok(new { ok = true, message, persona = PersonaStore.Get() })
                  : BadRequest(new { error = message });
    }

    [HttpPost("{id}/reject")]
    public IActionResult Reject(string id)
    {
        if (!PersonaProposalStore.Reject(id))
            return BadRequest(new { error = "Nothing pending to reject." });
        Refresh(id);
        return Ok(new { ok = true });
    }

    // So the proposing thread's card repaints as decided.
    private void Refresh(string id)
    {
        if (PersonaProposalStore.Find(id) is { } proposal)
            Llm?.NotifyThreadUpdated(proposal.ThreadKey);
    }
}
