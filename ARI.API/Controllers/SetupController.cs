using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using ARI.API.Auth;
using ARI.API.Data;
using Microsoft.Extensions.Logging;
using ARI.API.Setup;
using ARI.Common;
using ARI.LLM;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

// The part of the wizard that needs no sign-in.
[Route("api/v1/setup")]
[ApiController]
public class SetupController(UserStore users, AuthService auth, ILoggerFactory loggerFactory) : ControllerBase
{
    private readonly ILogger log = loggerFactory.CreateLogger("ARI.Setup");

    [HttpGet("status")]
    public IActionResult Status() => Ok(new
    {
        needsAccount     = users.CountUsers() == 0,
        setupComplete    = SetupState.SetupComplete,
        tutorialComplete = SetupState.TutorialComplete,
    });

    private static readonly object accountGate = new();

    // A current client sends a verifier made on the device; an older one sends the password, which becomes a verifier here.
    public record AccountRequest(string Token, string Username, string? Password, AuthController.VerifierRequest? Verifier = null);

    [HttpPost("account")]
    public IActionResult CreateAccount([FromBody] AccountRequest req)
    {
        // Two requests at once must not both see "no accounts yet".
        lock (accountGate)
        {
        if (users.CountUsers() > 0)
            return Conflict(new { error = "An account already exists." });

        string ip = ClientAddress.Of(HttpContext);
        if (!SetupState.TokenMatches(req.Token))
        {
            int attempts = users.RecordFailedAttempt(ip);
            if (attempts >= 3)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Too many wrong tokens. This IP has been locked out." });
            return Unauthorized(new { error = "That Setup Token is not right. It is printed in the ARI log (docker logs)." });
        }

        string name = (req.Username ?? "").Trim();
        if (AccountRules.CheckUsername(name) is { } usernameProblem)
            return BadRequest(new { error = usernameProblem });
        if (req.Verifier is not null ? !SrpChallenges.ValidVerifier(req.Verifier.Salt, req.Verifier.Verifier) : AccountRules.CheckPassword(req.Password) is not null)
            return BadRequest(new { error = req.Verifier is not null ? "That password setup is not valid." : AccountRules.CheckPassword(req.Password) });

        User user = users.CreateUser(name, "", Role.Admin, name);
        if (req.Verifier is not null)
            users.SetVerifier(user.Id, req.Verifier.Salt.ToLowerInvariant(), req.Verifier.Verifier.ToLowerInvariant(), mustChange: false);
        else
            users.SetPasswordAsVerifier(user.Id, req.Password!, mustChange: false);
        user = users.GetById(user.Id)!;
        users.ClearFailedAttempts(ip);
        SetupState.ClearToken();
        // The account made here is the Master, for good.
        SetupState.SetMaster(user.Id);
        log.LogInformation("[Setup] Admin account '{User}' created.", name);

        // A device that sent a verifier signs in through the encrypted sign-in next, so no unencrypted session is made for it.
        if (req.Verifier is not null)
            return Ok(new { token = "", role = user.Role.ToString(), displayName = user.DisplayName, mustChangePassword = false });

        string sessionId = Guid.NewGuid().ToString();
        (string token, UserSession session) = auth.IssueToken(user, sessionId, "Browser", false);
        users.CreateSession(session);
        AuthCookie.Set(Response, token, false, ClientAddress.IsHttps(HttpContext));
        return Ok(new { token, role = user.Role.ToString(), displayName = user.DisplayName, mustChangePassword = false });
        }
    }
}

[Route("api/v1/admin/setup")]
[ApiController]
public class AdminSetupController(PersistentData persistentData, ILoggerFactory loggerFactory) : ControllerBase
{
    private readonly ILogger log = loggerFactory.CreateLogger("ARI.Setup");

    public record InspectRequest(string Url);

    [HttpPost("inspect")]
    public async Task<IActionResult> Inspect([FromBody] InspectRequest req, CancellationToken ct)
    {
        if (!ModelInspector.TryParse(req.Url ?? "", out string repo, out string? file))
            return BadRequest(new { error = "That doesn't look like a Hugging Face link. Paste a model page or file link, e.g. https://huggingface.co/unsloth/Qwen3.5-9B-GGUF" });

        RepoListing listing = await ModelInspector.ListAsync(repo, file, ct);
        if (listing.Error is not null)
            return BadRequest(new { error = listing.Error });

        HardwareReport hw = HardwareInfo.Detect();
        if (listing.Files.Count == 0)
            return BadRequest(new { error = "No .gguf files were found there." });
        double kvPerTok   = ModelInspector.KvBytesPerToken(listing.Arch, listing.Files[listing.Files.Count / 2].SizeBytes);

        var files = listing.Files.Select(f =>
        {
            double perTok = listing.Arch is not null ? kvPerTok : ModelInspector.KvBytesPerToken(null, f.SizeBytes);
            int maxCtx = ModelInspector.MaxContext(hw.UsableBytes, f.SizeBytes, perTok);
            string fit = maxCtx >= 16384 ? "fits" : maxCtx > 0 ? "tight" : "no";
            return new
            {
                f.Path, f.Name, f.SizeBytes, f.Quant, f.DownloadUrl,
                fit, maxContext = maxCtx,
                needBytesAt8k = (long)(f.SizeBytes + perTok * 8192 + ModelInspector.OVERHEAD),
            };
        }).ToList();

        return Ok(new { repo, kvExact = listing.Arch is not null, hardware = hw, files });
    }

    public record ModelRequest(string Repo, string File, string DownloadUrl, long SizeBytes, int ContextSize);

    [HttpPost("model")]
    public IActionResult ChooseModel([FromBody] ModelRequest req)
    {
        if (SetupDownload.Running)
            return Conflict(new { error = "A download is already running." });
        if (string.IsNullOrWhiteSpace(req.Repo) || string.IsNullOrWhiteSpace(req.File) || string.IsNullOrWhiteSpace(req.DownloadUrl)
            || !System.Text.RegularExpressions.Regex.IsMatch(req.Repo, @"^[\w.-]+/[\w.-]+$") || req.Repo.Contains(".."))
            return BadRequest(new { error = "repo, file and downloadUrl are required." });
        if (!req.DownloadUrl.StartsWith("https://huggingface.co/", StringComparison.Ordinal) || !req.File.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "Only Hugging Face .gguf links are accepted." });

        string rel = $"{req.Repo.Split('/').Last()}/{Path.GetFileName(req.File)}";
        string modelName = Path.GetFileNameWithoutExtension(req.File);
        SetupDownload.Start(req.DownloadUrl, Path.Combine(Paths.Models, rel), req.SizeBytes, log, onDone: () =>
        {
            Model model = persistentData.GetModel(modelName) ?? persistentData.AddModel(new Model
            {
                Name = modelName, Path = rel, DownloadLink = req.DownloadUrl,
            });

            Server server = persistentData.GetServerByName("Main Server") ?? persistentData.AddServer(new Server
            {
                Name = "Main Server", Port = 8081, ContextSize = req.ContextSize,
                KvCacheQuantK = 8, KvCacheQuantV = 8, CurrentModelName = model.Name, BootStartup = true,
                Slots = [new NamedSlot { Name = "Default", ContextLimit = req.ContextSize }],
            });
            (Modules.Llm as LLMModule)?.AddServer(server);

            foreach (AgentDefinition a in persistentData.GetAgents())
                persistentData.MergeAgent(a.Name, new JsonObject { ["serverName"] = server.Name });
            SetupState.Set(setup: true);
            log.LogInformation("[Setup] Model {Model} downloaded; server '{Server}' created.", model.Name, server.Name);
        });
        return Ok();
    }

    [HttpGet("progress")]
    public IActionResult Progress() => Ok(SetupDownload.Snapshot());

    public record SetupPatch(bool? SetupComplete, bool? TutorialComplete);

    // setupComplete true means "continue without a model for now"; tutorialComplete false lets an admin run the tutorial again.
    [HttpPatch]
    public IActionResult Change([FromBody] SetupPatch req)
    {
        if (req.SetupComplete is true)
            SetupState.Set(setup: true);
        if (req.TutorialComplete is { } tutorial)
            SetupState.Set(tutorial: tutorial);
        return Ok(new { ok = true, setupComplete = SetupState.SetupComplete, tutorialComplete = SetupState.TutorialComplete });
    }
}

// One background download at a time, with progress the wizard polls.
public static class SetupDownload
{
    private static readonly object gate = new();
    private static readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static string phase = "idle", message = "";
    private static long done, total;

    public static bool Running => phase == "downloading";

    public static object Snapshot()
    {
        lock (gate)
            return new { phase, message, bytesDone = done, bytesTotal = total };
    }

    public static void Start(string url, string dest, long expected, ILogger log, Action onDone)
    {
        lock (gate)
        {
            phase = "downloading";
            message = "";
            done = 0;
            total = expected;
        }
        _ = Task.Run(async () =>
        {
            string part = dest + ".part";
            try
            {
                // A split model is every part, downloaded next to the first.
                List<string> urls = Model.SplitParts(url), dests = Model.SplitParts(dest);
                if (urls.Count != dests.Count) { urls = [url]; dests = [dest]; }
                for (int i = 0; i < urls.Count; i++)
                {
                    part = dests[i] + ".part";
                    if (File.Exists(dests[i]))
                    {
                        lock (gate) { done += new FileInfo(dests[i]).Length; if (urls.Count == 1) total = done; }
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(dests[i])!);
                    using HttpResponseMessage r = await http.GetAsync(urls[i], HttpCompletionOption.ResponseHeadersRead);
                    r.EnsureSuccessStatusCode();
                    if (urls.Count == 1 && r.Content.Headers.ContentLength is long len) lock (gate)
                        total = len;
                    await using Stream src = await r.Content.ReadAsStreamAsync();
                    await using (FileStream dst = File.Create(part))
                    {
                        byte[] buf = new byte[1 << 20];
                        int n;
                        while ((n = await src.ReadAsync(buf)) > 0)
                        {
                            await dst.WriteAsync(buf.AsMemory(0, n));
                            lock (gate)
                                done += n;
                        }
                    }
                    File.Move(part, dests[i], overwrite: true);
                }
                onDone();
                lock (gate)
                    phase = "done";
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[Setup] Model download failed.");
                try { File.Delete(part); } catch { }
                lock (gate)
                {
                    phase = "error";
                    message = ex.Message;
                }
            }
        });
    }
}
