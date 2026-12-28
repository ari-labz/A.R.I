using System.Text.Json;
using ARI.Common;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

// A plugin describes its own settings and actions; this only lists them and applies changes.
[Route("api/v1/admin/plugins")]
[ApiController]
public class PluginsController : ControllerBase
{
    [HttpGet]
    public IActionResult List() => Ok(new { plugins = PluginRegistry.All.Select(Card) });

    // A running plugin restarts so the change takes effect at once.
    [HttpPatch("{id}/settings")]
    public async Task<IActionResult> SetSettings(string id, [FromBody] Dictionary<string, JsonElement> changes)
    {
        if (PluginRegistry.Find(id) is not { } plugin)
            return NotFound(new { error = $"There is no plugin called {id}." });
        bool master = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value == Shared.MasterUserId;

        if (plugin.SetValues(changes, master) is { } problem)
            return BadRequest(new { error = problem });

        string? startError = null;
        await plugin.StopAsync();
        if (plugin.Enabled)
            startError = await plugin.StartAsync();
        return Ok(new { ok = true, startError, plugin = Card(plugin) });
    }

    [HttpPost("{id}/actions/{key}")]
    public async Task<IActionResult> Run(string id, string key)
    {
        if (PluginRegistry.Find(id) is not { } plugin)
            return NotFound(new { error = $"There is no plugin called {id}." });
        if (!plugin.Actions.Any(a => a.Key == key))
            return NotFound(new { error = $"{plugin.Name} has no action called {key}." });
        return Ok(new { message = await plugin.RunActionAsync(key) });
    }

    [HttpGet("{id}/page")]
    public IActionResult Page(string id) =>
        PluginRegistry.Find(id) is LLM.ScriptPlugin { PageHtml: { } html } ? Content(html, "text/plain; charset=utf-8") : NotFound(new { error = "That plugin has no page." });

    // Only while the plugin is switched on: its page manages what the running plugin uses.
    [HttpPost("{id}/page/{request}")]
    public async Task<IActionResult> PageRequest(string id, string request, [FromBody] JsonElement body)
    {
        if (PluginRegistry.Find(id) is not LLM.ScriptPlugin { HasPage: true } plugin)
            return NotFound(new { error = "That plugin has no page." });
        if (plugin.State != PluginState.Running)
            return BadRequest(new { error = $"Switch {plugin.Name} on to use its page." });
        try { return Ok(new { data = await plugin.PageRequestAsync(request, body) }); }
        catch (Exception e) { return BadRequest(new { error = e.Message }); }
    }

    // The ones that ship with ARI can't be removed.
    [HttpDelete("{id}")]
    public async Task<IActionResult> Remove(string id)
    {
        if (PluginRegistry.Find(id) is not LLM.ScriptPlugin && !LLM.CompiledPlugins.IsInstalled(id))
            return BadRequest(new { error = "Only plugins that were installed or written here can be removed." });
        return await LLM.ScriptPlugins.DeleteAsync(id) ? Ok(new { ok = true }) : NotFound(new { error = $"There is no plugin called {id}." });
    }

    // For a plugin dropped in by hand.
    [HttpPost("reload")]
    public async Task<IActionResult> Reload()
    {
        await LLM.ScriptPlugins.ReloadAsync();
        return Ok(new { plugins = PluginRegistry.All.Select(Card) });
    }

    // Never its settings. Only plugins written as source can be packed.
    [HttpGet("{id}/package")]
    public IActionResult Package(string id)
    {
        if (PluginRegistry.Find(id) is not LLM.ScriptPlugin)
            return BadRequest(new { error = "Only plugins written as source can be exported from here. A built plugin is packed by its own repo's release." });
        return LLM.ScriptPlugins.Export(id) is { } bytes ? File(bytes, "application/zip", id + ".ari") : NotFound(new { error = $"There is no plugin called {id}." });
    }

    // It arrives switched off.
    [HttpPost("install")]
    [RequestSizeLimit(LLM.CompiledPlugins.MAX_COMPILED_BYTES)]
    public async Task<IActionResult> Install()
    {
        (string? installed, string? error) = await LLM.ScriptPlugins.InstallAsync(Request.Body);
        if (error is not null)
            return BadRequest(new { error });
        return Ok(new { ok = true, id = installed, plugins = PluginRegistry.All.Select(Card) });
    }

    /// ##########################
    ///     The store
    /// ##########################
    [HttpGet("catalog")]
    public async Task<IActionResult> Catalog([FromQuery] bool refresh = false)
    {
        (List<LLM.CatalogEntry> entries, List<string> errors) = await LLM.PluginCatalog.LoadAsync(refresh);
        return Ok(new
        {
            plugins = entries.Select(e => new
            {
                id = e.Plugin.Id, name = e.Plugin.Name, description = e.Plugin.Description, author = e.Plugin.Author, repo = e.Plugin.Repo, featured = e.Plugin.Featured,
                hasIcon = !string.IsNullOrWhiteSpace(e.Plugin.Icon),
                latest = e.Plugin.Versions[0].Version, changelog = e.Plugin.Versions[0].Changelog, size = e.Plugin.Versions[0].Size,
                installed = e.Installed, installedVersion = e.InstalledVersion, updateAvailable = e.UpdateAvailable, source = e.Source,
            }),
            errors,
            sources = LLM.PluginCatalog.Sources(),
        });
    }

    public sealed record InstallFromCatalog(string Id, string? Version);

    // Installed switched off.
    [HttpPost("catalog/install")]
    public async Task<IActionResult> CatalogInstall([FromBody] InstallFromCatalog body)
    {
        string? error = await LLM.PluginCatalog.InstallAsync(body.Id, body.Version);
        return error is null ? Ok(new { ok = true, id = body.Id, plugins = PluginRegistry.All.Select(Card) }) : BadRequest(new { error });
    }

    [HttpGet("updates")]
    public async Task<IActionResult> Updates([FromQuery] bool refresh = false) => Ok(new { updates = await LLM.PluginCatalog.UpdatesAsync(refresh) });

    [HttpPost("updates")]
    public async Task<IActionResult> UpdateAll()
    {
        List<LLM.PluginUpdate> results = await LLM.PluginCatalog.UpdateAllAsync();
        return Ok(new { results, plugins = PluginRegistry.All.Select(Card) });
    }

    // Fetched by ARI so the page doesn't depend on where the catalog keeps it.
    [HttpGet("catalog/{id}/icon")]
    public async Task<IActionResult> CatalogIcon(string id)
    {
        (List<LLM.CatalogEntry> entries, _) = await LLM.PluginCatalog.LoadAsync(refresh: false);
        string? link = entries.FirstOrDefault(e => e.Plugin.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Plugin.Icon;
        if (string.IsNullOrWhiteSpace(link))
            return NotFound();
        try
        {
            byte[] bytes = Path.IsPathRooted(link) ? await System.IO.File.ReadAllBytesAsync(link) : await new HttpClient { Timeout = TimeSpan.FromSeconds(20) }.GetByteArrayAsync(link);
            return bytes.Length is > 8 and < 1_000_000 ? File(bytes, "image/png") : NotFound();
        }
        catch { return NotFound(); }
    }

    public sealed record CatalogSources(List<string> Extra);

    [HttpPut("catalog/sources")]
    public IActionResult SetSources([FromBody] CatalogSources body)
    {
        string? problem = LLM.PluginCatalog.SetExtraSources(body.Extra ?? new());
        return problem is null ? Ok(new { sources = ARI.LLM.PluginCatalog.Sources() }) : BadRequest(new { error = problem });
    }

    // A plugin without one gets a letter tile from the page.
    [HttpGet("{id}/icon")]
    public IActionResult Icon(string id) =>
        PluginRegistry.Find(id) is { Icon: { Length: > 0 } png } ? File(png, "image/png") : NotFound();

    [HttpGet("{id}/source")]
    public IActionResult SourceFile(string id, [FromQuery] string file)
    {
        if (PluginRegistry.Find(id) is not { } plugin)
            return NotFound(new { error = $"There is no plugin called {id}." });
        return plugin.Source.TryGetValue(file ?? "", out string? text) ? Content(text, "text/plain; charset=utf-8") : NotFound(new { error = "That file isn't part of the plugin." });
    }

    private static object Card(IPlugin p) => new
    {
        id = p.Id,
        name = p.Name,
        description = p.Description,
        author = p.Author,
        hasIcon = p.Icon is { Length: > 0 },
        removable = p is LLM.ScriptPlugin || LLM.CompiledPlugins.IsInstalled(p.Id),
        exportable = p is LLM.ScriptPlugin,
        hasPage = p is LLM.ScriptPlugin { HasPage: true },
        version = LLM.CompiledPlugins.VersionOf(p.Id) ?? LLM.ScriptPlugins.VersionOf(p.Id),
        tools = p is LLM.IToolProvider tp ? tp.Tools.Select(t => new { name = t.Name, description = t.Description }) : [],
        toolsDescription = (p as LLM.IToolProvider)?.ToolsDescription,
        source = p.Source.Select(f => new { name = f.Key, lines = f.Value.Count(c => c == (char)10) + 1 }),
        enabled = p.Enabled,
        state = p.State.ToString().ToLowerInvariant(),
        status = p.Status,
        settings = p.Settings.Select(s => new { key = s.Key, label = s.Label, type = s.Type.ToString().ToLowerInvariant(), help = s.Help, placeholder = s.Placeholder }),
        values = p.GetValues(),
        actions = p.Actions.Select(a => new { key = a.Key, label = a.Label, help = a.Help, confirm = a.Confirm }),
    };
    /// ##########################
}
