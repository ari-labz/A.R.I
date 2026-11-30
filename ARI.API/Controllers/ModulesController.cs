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

public record ModuleInfo(string Key, string Name, string Description, bool Enabled, bool Running, bool Required);

[Route("api/v1/admin/modules")]
[ApiController]
public class ModulesController(ILogger<ModulesController> logger) : ControllerBase
{
    // Keys match AriConfig.json's Modules object, the only place a module's on/off state is stored.
    private static readonly (string Key, string Name, string Description, bool Required)[] catalogue =
    [
        ("LLM", "Language model",
         "Runs the local model servers behind every reply Ari gives. With this off Ari cannot think or hold a conversation.", true),
        ("API", "Web control panel",
         "Serves this control panel and the web chat. Turning it off would leave no way to turn it back on.", true),
        ("Voice", "Voice",
         "Speaks Ari's replies out loud, installs the speech engines and trains new voices from your recordings. Turns on the Talk mode in the chat.", false),
        ("Listener", "Listener",
         "Transcribes your microphone with Whisper so you can talk to Ari instead of typing.", false),
        ("Brain", "Brain",
         "Stores Ari's long-term memory as an Obsidian vault of notes she can search and add to.", false),
        ("ImageGen", "Image generation",
         "Draws images for Ari with Stable Diffusion through ComfyUI, which Ari installs and starts only while it is making one.", false),
        ("Calendar", "Calendar",
         "Ari's own calendar of events and reminders — events feed her context, reminders trigger a real message from her at their scheduled time.", false),
    ];

    private static bool IsRunning(string key) => key switch
    {
        "LLM"            => Modules.Llm            is not null,
        "Voice"          => Modules.Voice          is not null,
        // Always registered as the training tracker, so only setup being complete means it is on.
        "VoiceSynthesis" => Modules.VoiceSynthesis?.IsSetupComplete ?? false,
        "Listener"       => Modules.Listener       is not null,
        "Brain"          => Modules.Brain          is not null,
        "ImageGen"       => Modules.ImageGen       is not null,
        "Calendar"       => Modules.Calendar       is not null,
        // Answering this request is itself proof the web panel is up.
        "API"            => true,
        _                => false,
    };

    [HttpGet]
    public IActionResult GetModules()
    {
        JsonObject? modules = ReadModulesNode(out string? error);
        if (modules is null)
            return StatusCode(StatusCodes.Status500InternalServerError, new { error });

        List<ModuleInfo> result = catalogue.Select(m =>
        {
            // A module newer than the user's AriConfig.json has no node yet, and ARI.API can't ask ARI.Core for the default.
            bool? explicitlySet = modules[m.Key]?["Enabled"]?.GetValue<bool>();
            bool running = IsRunning(m.Key);
            return new ModuleInfo(m.Key, m.Name, m.Description,
                Enabled:  explicitlySet ?? running,
                Running:  running,
                Required: m.Required);
        }).ToList();

        return Ok(new { modules = result });
    }

    [HttpPatch("{id}")]
    public async Task<IActionResult> SetEnabled(string id, [FromBody] SetModuleEnabledRequest req)
    {
        string key = id;
        (string Key, string Name, string Description, bool Required) entry = catalogue.FirstOrDefault(m => m.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (entry.Key is null)
            return NotFound(new { error = $"Unknown module '{key}'." });

        if (entry.Required && !req.Enabled)
            return BadRequest(new { error = $"{entry.Name} cannot be turned off — {entry.Description}" });

        string path = Paths.AriConfig;
        JsonObject? modules = ReadModulesNode(out string? error, out JsonNode? root);
        if (modules is null || root is null)
            return StatusCode(StatusCodes.Status500InternalServerError, new { error });

        // A module newer than this file has no node yet, so the first toggle creates one rather than failing.
        if (modules[entry.Key] is not JsonObject moduleNode)
        {
            moduleNode = new JsonObject();
            modules[entry.Key] = moduleNode;
        }

        moduleNode["Enabled"] = req.Enabled;

        // Voice is one switch for speaking and for training: the training half has no use on its own.
        if (entry.Key.Equals("Voice", StringComparison.OrdinalIgnoreCase))
        {
            if (modules["VoiceSynthesis"] is not JsonObject t)
            {
                t = new JsonObject();
                modules["VoiceSynthesis"] = t;
            }
            t["Enabled"] = req.Enabled;
        }

        try
        {
            // Rewritten through the parsed tree so every other setting, including ${SECRET} placeholders, comes back exactly as it went in.
            string json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            ConfigFile.Write(path, json);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Modules] Failed to write {Path}.", path);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"Could not save AriConfig.json: {ex.Message}" });
        }

        // Null means it happened live; any other text is "needs a restart" or a real failure.
        string? lifecycleResult = Modules.Lifecycle is { } lifecycle
            ? await (req.Enabled ? lifecycle.StartModule(entry.Key) : lifecycle.StopModule(entry.Key))
            : "No running instance to apply this to.";
        bool appliedNow = lifecycleResult is null;

        logger.LogInformation("[Modules] {Module} set to {State} — {Effect}.", entry.Name, req.Enabled ? "enabled" : "disabled",
            appliedNow ? "applied immediately" : $"takes effect on next restart ({lifecycleResult})");

        return Ok(new { key = entry.Key, enabled = req.Enabled, restartRequired = !appliedNow, message = appliedNow ? null : lifecycleResult });
    }

    private static JsonObject? ReadModulesNode(out string? error) => ReadModulesNode(out error, out _);

    private static JsonObject? ReadModulesNode(out string? error, out JsonNode? root)
    {
        error = null;
        root  = null;
        string path = Paths.AriConfig;

        if (!System.IO.File.Exists(path))
        {
            error = $"No AriConfig.json found at {path}.";
            return null;
        }

        try
        {
            root = JsonNode.Parse(System.IO.File.ReadAllText(path),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        }
        catch (Exception ex)
        {
            error = $"Could not read AriConfig.json: {ex.Message}";
            return null;
        }

        if (root?["Modules"] is not JsonObject modules)
        {
            error = "AriConfig.json has no \"Modules\" section.";
            return null;
        }

        return modules;
    }
}

public record SetModuleEnabledRequest(bool Enabled);
