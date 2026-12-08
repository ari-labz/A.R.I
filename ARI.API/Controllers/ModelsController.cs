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
///     LLM Models & Servers API
/// ##########################
[Route("api/v1/admin/models")]
[ApiController]
public class ModelsController(PersistentData persistentData) : ControllerBase
{
    private LLMModule? llm => (LLMModule?)Modules.Llm;
    private string ModelsPath => llm?.ModelsPath ?? "";

    [HttpGet]
    public IActionResult GetModels()
    {
        Dictionary<string, string> notes      = persistentData.GetAllNotes();
        string mPath   = ModelsPath;

        HashSet<string?> activeModelNames  = llm?.Servers.Select(s => s.ActiveModel?.Name).Where(n => n is not null).ToHashSet() ?? [];
        HashSet<string?> startupModelNames = persistentData.GetServers().Select(s => s.CurrentModelName).Where(n => n is not null).ToHashSet();

        var models = persistentData.GetModels().Select(m =>
        {
            m.RefreshDownloadedState(mPath);
            return new
            {
                name               = m.Name,
                downloadLink       = m.DownloadLink,
                mmprojDownloadLink = m.MmprojDownloadLink,
                downloaded         = m.Downloaded,
                modelSize          = m.ModelSize,
                fileSizeMb         = m.FileSizeBytes > 0 ? Math.Round(m.FileSizeBytes / 1048576.0) : (double?)null,
                kvArch             = m.KvArch is { } a ? new { nLayers = a.NLayers, nKvHeads = a.NKvHeads, headDim = a.HeadDim } : null,
                moe                = m.MoE,
                mtp                = m.MTP,
                supportsThinking   = m.SupportsThinking,
                supportsReasoningEffort = m.SupportsReasoningEffort,
                notes              = notes.TryGetValue(m.Name, out string? n) ? n : "",
                active             = activeModelNames.Contains(m.Name),
                isStartup          = startupModelNames.Contains(m.Name),
            };
        }).ToList();

        var servers = persistentData.GetServers().Select(s =>
        {
            ServerStatus status = llm?.Servers.FirstOrDefault(r => r.Id == s.Id)?.Status ?? ServerStatus.Offline;
            Model?    active = llm?.Servers.FirstOrDefault(r => r.Id == s.Id)?.ActiveModel;
            DownloadProgress? dl = llm?.Servers.FirstOrDefault(r => r.Id == s.Id)?.Download;
            return new
            {
                id              = s.Id,
                startError      = llm?.Servers.FirstOrDefault(r => r.Id == s.Id)?.StartError,
                download        = dl is null ? null : new { file = dl.File, doneBytes = dl.DoneBytes, totalBytes = dl.TotalBytes, bytesPerSec = dl.BytesPerSec },
                name            = s.Name,
                status          = status.ToString(),
                activeModelName = active?.Name,
                endpoint        = s.FullEndpoint,
                port            = s.Port,
                contextSize     = s.ContextSize,
                parallelSlots   = s.ParallelSlots,
                slots           = s.Slots,
                kvCacheQuantK   = s.KvCacheQuantK,
                kvCacheQuantV   = s.KvCacheQuantV,

                currentModelName = s.CurrentModelName,
                autoStart       = s.BootStartup,
                unifiedCache    = s.UnifiedCache,

                temperature      = s.Temperature,
                topP             = s.TopP,
                topK             = s.TopK,
                minP             = s.MinP,
                topNSigma        = s.TopNSigma,
                typicalP         = s.TypicalP,
                xtcProbability   = s.XtcProbability,
                xtcThreshold     = s.XtcThreshold,
                dynatempRange    = s.DynatempRange,
                dynatempExp      = s.DynatempExp,
                repeatLastN      = s.RepeatLastN,
                repeatPenalty    = s.RepeatPenalty,
                presencePenalty  = s.PresencePenalty,
                frequencyPenalty = s.FrequencyPenalty,
                dryMultiplier    = s.DryMultiplier,
                dryBase          = s.DryBase,
                dryAllowedLength = s.DryAllowedLength,
                dryPenaltyLastN  = s.DryPenaltyLastN,
                drySequenceBreakers = s.DrySequenceBreakers,
                mirostat         = s.Mirostat,
                mirostatLr       = s.MirostatLr,
                mirostatEnt      = s.MirostatEnt,
                seed             = s.Seed,
            };
        }).ToList();

        return Ok(new { models, servers });
    }
/// ##########################


    /// ##########################
    ///     Model CRUD
    /// ##########################
    [HttpPost]
    public IActionResult AddModel([FromBody] Model model)
    {
        if (!SafeNames.IsSafe(model.Name))
            return BadRequest(new { error = "name is required and must be a plain name." });
        // A model path may not be absolute or climb out of the models folder.
        model.Path ??= "";
        model.MmprojPath ??= "";
        if (Path.IsPathRooted(model.Path) || model.Path.Contains("..") || Path.IsPathRooted(model.MmprojPath) || model.MmprojPath.Contains(".."))
            return BadRequest(new { error = "path must stay inside the models folder." });

        persistentData.AddModel(model);
        model.RefreshDownloadedState(ModelsPath);
        return Ok(model);
    }

    // Fetches a registered model's files now, instead of waiting for a server to start with it.
    [HttpPost("{id}/download")]
    public IActionResult DownloadModel(string id, [FromServices] ILogger<ModelsController> log)
    {
        Model? model = persistentData.GetModel(id);
        if (model is null)
            return NotFound(new { error = "Model not found." });
        static bool Hf(string? u) => string.IsNullOrWhiteSpace(u) || u.StartsWith("https://huggingface.co/", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(model.DownloadLink) || !Hf(model.DownloadLink) || !Hf(model.MmprojDownloadLink))
            return BadRequest(new { error = "Only models with a Hugging Face download link can be downloaded here." });
        if (!Setup.ModelDownloads.Start(model, ModelsPath, log, () => model.RefreshDownloadedState(ModelsPath)))
            return Conflict(new { error = "This model is already downloading." });
        return Ok(new { started = true });
    }

    [HttpGet("{id}/download")]
    public IActionResult DownloadProgress(string id) =>
        Setup.ModelDownloads.Get(id) is { } p
            ? Ok(new { phase = p.Phase, file = p.File, bytesDone = p.Done, bytesTotal = p.Total, error = p.Error })
            : Ok(new { phase = "idle" });

    [HttpDelete("{id}/download")]
    public IActionResult CancelDownload(string id) => Ok(new { cancelled = Setup.ModelDownloads.Cancel(id) });

    [HttpPatch("{id}")]
    public IActionResult UpdateModel(string id, [FromBody] JsonObject changes)
    {
        Model? existing = persistentData.GetModel(id);
        if (existing is null)
            return NotFound(new { error = "Model not found." });

        JsonObject merged = JsonSerializer.SerializeToNode(existing)!.AsObject();
        foreach ((string key, JsonNode? value) in changes)
            if (key is not ("name" or "notes"))
                merged[key] = value?.DeepClone();
        Model updated = merged.Deserialize<Model>()!;
        if (Path.IsPathRooted(updated.Path) || updated.Path.Contains("..") || Path.IsPathRooted(updated.MmprojPath) || updated.MmprojPath.Contains(".."))
            return BadRequest(new { error = "path must stay inside the models folder." });

        persistentData.UpdateModel(updated);
        if (changes["notes"] is JsonNode notes)
            persistentData.SetNote(updated.Name, notes.GetValue<string?>() ?? "");
        updated.RefreshDownloadedState(ModelsPath);
        return Ok(updated);
    }

    private static readonly HttpClient hfClient = new() { Timeout = TimeSpan.FromSeconds(20) };

    // Fetched by the server, which already downloads models and so is known to reach Hugging Face.
    [HttpGet("hf-tree")]
    public async Task<IActionResult> HfTree([FromQuery] string? repo, CancellationToken ct)
    {
        if (repo is null || !Regex.IsMatch(repo, @"^[A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*$"))
            return BadRequest(new { error = "That isn't a Hugging Face repo — expected owner/name." });
        try
        {
            using HttpResponseMessage r = await hfClient.GetAsync($"https://huggingface.co/api/models/{repo}/tree/main?recursive=true", ct);
            // Hugging Face answers 401, not 404, for a repo that doesn't exist or is gated.
            if (r.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Unauthorized)
                return NotFound(new { error = "Repo not found (or it's private)." });
            if (!r.IsSuccessStatusCode)
                return StatusCode(StatusCodes.Status502BadGateway, new { error = $"Hugging Face answered HTTP {(int)r.StatusCode}." });
            return Content(await r.Content.ReadAsStringAsync(ct), "application/json");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { error = $"The A·R·I server couldn't reach Hugging Face ({ex.Message})." });
        }
    }

    // Nothing is touched when another model still uses the same file.
    [HttpDelete("{id}")]
    public IActionResult DeleteModel(string id, [FromQuery] bool deleteFile = false)
    {
        Model? model = persistentData.GetModel(id);
        if (model is null)
            return NotFound(new { error = "Model not found." });

        long freedBytes = 0;
        List<string> deleted = new(), kept = new();

        if (deleteFile)
        {
            foreach (Server running in llm?.Servers.Where(s => s.Status != ServerStatus.Offline
                && s.ActiveModel is not null && s.ActiveModel.Name.Equals(model.Name, StringComparison.OrdinalIgnoreCase)).ToList() ?? new())
                running.Stop();

            string root = Path.GetFullPath(ModelsPath);
            List<Model> others = persistentData.GetModels().Where(o => !o.Name.Equals(model.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            bool UsedByAnother(string rel) => others.Any(o =>
                string.Equals(o.Path, rel, StringComparison.OrdinalIgnoreCase) || string.Equals(o.MmprojPath, rel, StringComparison.OrdinalIgnoreCase));

            try
            {
                foreach (string rel in new[] { model.Path, model.MmprojPath }.Where(p => !string.IsNullOrWhiteSpace(p)))
                {
                    string full = Path.GetFullPath(Path.Combine(root, rel));
                    if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        kept.Add($"{rel} (outside the models folder)");
                        continue;
                    }
                    if (UsedByAnother(rel))
                    {
                        kept.Add($"{rel} (also used by another model)");
                        continue;
                    }
                    foreach (string file in new[] { full, full + ".tmp" })
                    {
                        if (!System.IO.File.Exists(file))
                            continue;
                        freedBytes += new FileInfo(file).Length;
                        System.IO.File.Delete(file);
                        deleted.Add(Path.GetRelativePath(root, file));
                    }
                    // A model kept in its own folder leaves it behind once its files are gone.
                    string? dir = Path.GetDirectoryName(full);
                    if (dir is not null && dir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                        && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"Couldn't delete the model's files: {ex.Message}. It was not removed from the list." });
            }
        }

        persistentData.RemoveModel(model.Name);
        return Ok(new { ok = true, freedBytes, deleted, kept });
    }

    // One dial for every agent: it scales thinking budgets and drives the reasoning_effort field where supported.
    [HttpGet("~/api/v1/reasoningEffort")]
    public IActionResult GetReasoningEffort() => Ok(new
    {
        step        = ReasoningEffortStore.Step,
        level       = ReasoningEffortStore.Level,
        levels      = ReasoningEffortStore.Levels,
        multipliers = ReasoningEffortStore.Multipliers,
        // The composer shows the dial only when the model that will answer supports it.
        support     = new
        {
            dialogue = AgentModelSupportsEffort("Dialogue"),
            coder    = AgentModelSupportsEffort("Coder"),
        },
    });

    private bool AgentModelSupportsEffort(string agentName)
    {
        if (llm is null || !llm.Agents.TryGetValue(agentName, out Agent? agent))
            return false;
        Server? srv = llm.Servers.FirstOrDefault(s => s.Name == agent.ServerName);
        return srv?.ActiveModel?.SupportsReasoningEffort == true;
    }
    /// ##########################
}
