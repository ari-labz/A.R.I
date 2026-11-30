using ARI.API.Data;
using ARI.Common;
using ARI.ImageGen;
using ARI.LLM;
using ARI.Voice;
using ARI.VoiceSynthesis;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ARI.API.Controllers;

/// ##########################
///     Agents API
/// ##########################
[Route("api/v1/admin/agents")]
[ApiController]
public class AgentsController(PersistentData persistentData) : ControllerBase
{
    private LLMModule? Llm => (LLMModule?)Modules.Llm;

    [HttpGet]
    public IActionResult GetAgents()
    {
        IReadOnlyList<AgentDefinition> agents = persistentData.GetAgents();
        JsonObject shared = persistentData.GetSharedForUi();
        var servers = persistentData.GetServers().Select(s => new { name = s.Name, slots = s.Slots });
        return Ok(new { agents, shared, servers });
    }

    // A custom agent can never shadow a shipped one.
    private static readonly string[] reservedNames = ["Dialogue", "Coder", "Context", "Awareness", "Memory", "Engram", "Curiosity", "Subagent", "Dreamer", "Shared"];

    public sealed record NewAgent(string Name, string? ServerName, string? SlotName, string? AgentPrompt, bool ReadOnly = false);

    // Added to the running server so a pipeline can use it straight away.
    [HttpPost]
    public IActionResult CreateAgent([FromBody] NewAgent req)
    {
        string name = (req.Name ?? "").Trim();
        if (name.Length is 0 or > 40 || !Regex.IsMatch(name, @"^[A-Za-z0-9][A-Za-z0-9 _-]*$"))
            return BadRequest(new { error = "Use letters, numbers, spaces, - or _ (up to 40 characters)." });
        if (reservedNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            return BadRequest(new { error = $"'{name}' is the name of a built-in agent." });
        Server? server = persistentData.GetServers().FirstOrDefault(s => s.Name == req.ServerName) ?? persistentData.GetServers().FirstOrDefault();
        if (!persistentData.CreateCustomAgent(name, server?.Name ?? "", req.SlotName, req.AgentPrompt ?? "", req.ReadOnly))
            return Conflict(new { error = $"An agent called '{name}' already exists." });
        LoadLive(name);
        return Ok(new { ok = true });
    }

    // Shipped agents can't be deleted, only switched off.
    [HttpDelete("{id}")]
    public IActionResult DeleteAgent(string id)
    {
        if (persistentData.GetAgentEntryJson(id) is { } entry && JsonNode.Parse(entry)?.AsObject().Any(kv => kv.Key.Equals("System", StringComparison.OrdinalIgnoreCase) && kv.Value?.GetValue<bool>() == true) == true)
            return BadRequest(new { error = $"'{id}' is shipped with A·R·I and used by its own pipelines. You can edit it but not delete it." });
        if (!persistentData.RemoveCustomAgent(id))
            return NotFound(new { error = $"'{id}' is not a custom agent." });
        Llm?.RemoveCustomAgent(id);
        // No pipeline step is left pointing at nothing.
        if (persistentData.GetPipelinesRaw() is { } pipelines && PipelineGraph.RemoveMissingAgents(pipelines, name => !name.Equals(id, StringComparison.OrdinalIgnoreCase)))
        {
            persistentData.SavePipelinesRaw(pipelines);
            Llm?.ReloadPipelines();
        }
        return Ok(new { ok = true });
    }

    // Read at startup, so it takes effect on restart.
    [HttpPatch("shared")]
    public IActionResult UpdateShared([FromBody] JsonObject req)
    {
        persistentData.MergeShared(req);
        return Ok(new { ok = true, restartRequired = true });
    }

    [HttpPatch("{id}")]
    public IActionResult UpdateAgent(string id, [FromBody] JsonObject req)
    {
        // Merged rather than replaced, so fields the panel doesn't know about survive.
        string name = id;
        if (!persistentData.MergeAgent(name, req))
            return NotFound(new { error = $"Agent '{name}' not found." });

        if (Llm is not null)
        {
            string? server = req["serverName"]?.GetValue<string>(), slot = req["slotName"]?.GetValue<string>();
            Llm.ApplyAgentPatch(name, req);
            if (server is not null)
                Llm.AssignAgentServer(name, server);
            // Null or empty means any free slot on its server.
            if (req.ContainsKey("slotName"))
                Llm.AssignAgentSlot(name, slot);
            // Rebuilt from its saved entry so an edited prompt applies to the next run too.
            if (Llm.Agents.TryGetValue(name, out Agent? live) && live.GetType().Name == "CustomAgent")
                LoadLive(name);
        }

        return Ok(new { ok = true });
    }

    private void LoadLive(string name)
    {
        if (Llm is null || persistentData.GetAgentEntryJson(name) is not { } json)
            return;
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement entry = doc.RootElement.Clone();
        if (!Llm.ReplaceCustomAgent(entry))
            Llm.AddCustomAgent(entry);
    }
}
