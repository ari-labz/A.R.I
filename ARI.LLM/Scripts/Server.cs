using ARI.Common;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

public enum ServerStatus { Offline, Starting, Online, Stopping }

public class NamedSlot
{
    [JsonPropertyName("id")]           public Guid   Id           { get; init; } = Guid.NewGuid();
    [JsonPropertyName("name")]         public string Name         { get; set; } = "";
    [JsonPropertyName("contextLimit")] public int    ContextLimit { get; set; } = 8192;

    // A conversation keeps its lane so that lane's cache stays warm.
    [JsonPropertyName("pool")]        public string? Pool         { get; set; }
}

public class Server : IDisposable
{
    /// ##########################
    ///     Constants
    /// ##########################
    private const double DEFAULT_TEMPERATURE = 0.80;
    private const int HEALTH_CHECK_POLL_INTERVAL_MS = 1000;
    private const int IDLE_CHECK_POLL_INTERVAL_MS = 500;
    /// ##########################


    /// ##########################
    ///     Persisted config
    /// ##########################
    [JsonPropertyName("id")]
    public Guid Id { get; init; } = Guid.NewGuid();

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("endpoint")]
    public string Endpoint { get; set; } = "http://127.0.0.1";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 8081;

    // Saved as contextSize, the name llama-server knows.
    [JsonPropertyName("contextSize")]
    public int ContextSize
    {
        get => contextSize;
        set
        {
            contextSize = value;
            contextSizeRead = true;
        }
    }
    private int contextSize = 32768;
    private bool contextSizeRead;

    // Read so old configs keep their size; never written back.
    [JsonPropertyName("kvCache"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LegacyKvCache
    {
        get => 0;
        set
        {
            if (value > 0 && !contextSizeRead)
                contextSize = value;
        }
    }

    [JsonPropertyName("kvCacheQuantK")]
    public int KvCacheQuantK { get; set; } = 4;

    [JsonPropertyName("kvCacheQuantV")]
    public int KvCacheQuantV { get; set; } = 4;

    // The list is the source of truth for -np.
    [JsonPropertyName("slots")]
    public List<NamedSlot> Slots { get; set; } = new() { new NamedSlot { Name = "Default", ContextLimit = 32768 } };

    [JsonIgnore]
    public int ParallelSlots => Math.Max(1, Slots.Count);
    /// ##########################


    /// ##########################
    ///     Lanes
    /// ##########################
    // One request at a time per lane, but lanes run side by side.

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, LLMQueue> laneQueues = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> laneLoad = new();
    private int laneTurn;

    internal LLMQueue QueueForLane(NamedSlot lane) => laneQueues.GetOrAdd(lane.Id, _ => new LLMQueue());

    internal int LaneLoad(NamedSlot lane) => laneLoad.TryGetValue(lane.Id, out int n) ? n : 0;
    internal void LaneBusy(NamedSlot lane, int delta) => laneLoad.AddOrUpdate(lane.Id, Math.Max(0, delta), (_, n) => Math.Max(0, n + delta));

    internal NamedSlot LaneFor(NamedSlot basis, System.Collections.Concurrent.ConcurrentDictionary<string, Guid> assigned)
    {
        if (string.IsNullOrWhiteSpace(basis.Pool))
            return basis;
        string pool = basis.Pool.Trim();
        List<NamedSlot> lanes = Slots.Where(s => string.Equals(s.Pool?.Trim(), pool, StringComparison.OrdinalIgnoreCase)).ToList();
        if (lanes.Count <= 1)
            return basis;
        if (assigned.TryGetValue(pool, out Guid id) && lanes.FirstOrDefault(s => s.Id == id) is { } kept)
            return kept;
        int start = Interlocked.Increment(ref laneTurn);
        NamedSlot pick = Enumerable.Range(0, lanes.Count).Select(i => lanes[(start + i) % lanes.Count]).MinBy(LaneLoad)!;
        assigned[pool] = pick.Id;
        return pick;
    }

    // Agents bound only to the server never use these.
    internal readonly HashSet<Guid> Held = new();

    internal List<NamedSlot> FreeLanes() { lock (Held) return Slots.Where(s => !Held.Contains(s.Id)).ToList(); }

    // It keeps its slot so the cache stays warm.
    internal NamedSlot? PickLane(System.Collections.Concurrent.ConcurrentDictionary<string, Guid> assigned, int needed)
    {
        List<NamedSlot> lanes = FreeLanes();
        if (lanes.Count == 0)
            return null;
        string key = "server:" + Id;
        List<NamedSlot> fits = lanes.Where(l => l.ContextLimit >= needed).ToList();
        // Too big for any: the biggest, and compaction trims it.
        if (fits.Count == 0)
            fits = [lanes.MaxBy(l => l.ContextLimit)!];
        NamedSlot? current = assigned.TryGetValue(key, out Guid id) ? fits.FirstOrDefault(l => l.Id == id) : null;
        NamedSlot pick = current is not null && LaneLoad(current) == 0 ? current
            : fits.Where(l => LaneLoad(l) == 0).OrderBy(l => l.ContextLimit).FirstOrDefault()
              ?? current
              ?? fits.OrderBy(LaneLoad).ThenBy(l => l.ContextLimit).First();
        assigned[key] = pick.Id;
        return pick;
    }

    internal NamedSlot? AssignedLane(System.Collections.Concurrent.ConcurrentDictionary<string, Guid> assigned) =>
        assigned.TryGetValue("server:" + Id, out Guid id) ? Slots.FirstOrDefault(s => s.Id == id) : null;

    internal bool IsPooled(NamedSlot slot) =>
        !string.IsNullOrWhiteSpace(slot.Pool) && Slots.Count(s => string.Equals(s.Pool?.Trim(), slot.Pool.Trim(), StringComparison.OrdinalIgnoreCase)) > 1;

    // May exceed ContextSize, since not all slots peak at once.
    [JsonIgnore]
    public int TotalAllocatedContext => Slots.Sum(s => s.ContextLimit);

    [JsonPropertyName("currentModelName")]
    public string? CurrentModelName { get; set; }

    [JsonPropertyName("bootStartup")]
    public bool BootStartup { get; set; } = true;

    [JsonPropertyName("unifiedCache")]
    public bool UnifiedCache { get; set; } = false;

    // Off by default: vision costs RAM the coding and dialogue agents don't need.
    [JsonPropertyName("visionEnabled")]
    public bool VisionEnabled { get; set; } = false;

    // On the hybrid-SSM Qwen3.6 models a checkpoint is what makes a cache hit possible.
    [JsonPropertyName("ctxCheckpoints")]
    public int CtxCheckpoints { get; set; } = 32;

    // Caps the RAM used to stash idle slot states.
    [JsonPropertyName("cacheRamMib")]
    public int CacheRamMib { get; set; } = 8192;

    // 2048 suits big discrete GPUs; Apple Silicon usually wants less.
    [JsonPropertyName("ubatch")]
    public int UBatch { get; set; } = 2048;

    // Only used for MTP models; 0 turns it off.
    [JsonPropertyName("mtpDraftMax")]
    public int MtpDraftMax { get; set; } = 3;

    // Unset (0) uses llama-server's default.
    [JsonPropertyName("mtpDraftPMin")]
    public double MtpDraftPMin { get; set; } = 0;

    // Off: it cleared the chat slot and made every turn re-prefill (see KV cache idle slots).
    [JsonPropertyName("cacheIdleSlots")]
    public bool CacheIdleSlots { get; set; } = false;
    /// ##########################


    /// ##########################
    ///     Sampler defaults (the catch-all every agent falls back to)
    /// ##########################
    // A server's sampler settings are never blank; they seed from llama.cpp's own defaults.

    [JsonPropertyName("temperature")]      public double Temperature      { get; set; } = DEFAULT_TEMPERATURE;
    [JsonPropertyName("topP")]             public double TopP             { get; set; } = 0.95;
    [JsonPropertyName("topK")]             public int    TopK             { get; set; } = 40;
    [JsonPropertyName("minP")]             public double MinP             { get; set; } = 0.05;
    [JsonPropertyName("topNSigma")]        public double TopNSigma        { get; set; } = -1.00;
    [JsonPropertyName("typicalP")]         public double TypicalP         { get; set; } = 1.00;
    [JsonPropertyName("xtcProbability")]   public double XtcProbability   { get; set; } = 0.00;
    [JsonPropertyName("xtcThreshold")]     public double XtcThreshold     { get; set; } = 0.10;
    [JsonPropertyName("dynatempRange")]    public double DynatempRange    { get; set; } = 0.00;
    [JsonPropertyName("dynatempExp")]      public double DynatempExp      { get; set; } = 1.00;
    [JsonPropertyName("repeatLastN")]      public int    RepeatLastN      { get; set; } = 64;
    [JsonPropertyName("repeatPenalty")]    public double RepeatPenalty    { get; set; } = 1.00;
    [JsonPropertyName("presencePenalty")]  public double PresencePenalty  { get; set; } = 0.00;
    [JsonPropertyName("frequencyPenalty")] public double FrequencyPenalty { get; set; } = 0.00;
    [JsonPropertyName("dryMultiplier")]    public double DryMultiplier    { get; set; } = 0.00;
    [JsonPropertyName("dryBase")]          public double DryBase          { get; set; } = 1.75;
    [JsonPropertyName("dryAllowedLength")] public int    DryAllowedLength { get; set; } = 2;
    [JsonPropertyName("dryPenaltyLastN")]  public int    DryPenaltyLastN  { get; set; } = 0;
    [JsonPropertyName("drySequenceBreakers")] public string[] DrySequenceBreakers { get; set; } = new[] { "\n", ":", "\"", "*" };
    [JsonPropertyName("mirostat")]         public int    Mirostat         { get; set; } = 0;
    [JsonPropertyName("mirostatLr")]       public double MirostatLr       { get; set; } = 0.10;
    [JsonPropertyName("mirostatEnt")]      public double MirostatEnt      { get; set; } = 5.00;
    [JsonPropertyName("seed")]             public long   Seed             { get; set; } = -1;
    /// ##########################


    /// ##########################
    ///     Runtime state (not persisted)
    /// ##########################
    [JsonIgnore] public ServerStatus Status { get; private set; } = ServerStatus.Offline;
    [JsonIgnore] public int Pid { get; private set; } = -1;
    [JsonIgnore] public Model? ActiveModel { get; private set; }

    [JsonIgnore] public DownloadProgress? Download { get; private set; }

    // Cleared by the next start.
    [JsonIgnore] public string? StartError { get; private set; }

    [JsonIgnore] public string FullEndpoint => $"{Endpoint}:{Port}";

    [JsonIgnore] public bool IsRunning => llamaProcess is not null && !llamaProcess.HasExited;
    /// ##########################


    /// ##########################
    ///     Internals
    /// ##########################
    private ILogger? _logger;
    private Process? llamaProcess;
    // Kept out of ARI's console and log.
    private StreamWriter? llamaLog;
    private string _modelsPath = "";
    private string serverDir  = "";

    public void SetLogger(ILogger logger) => _logger = logger;

    private ILogger Log => _logger ?? Shared.Logger;
    /// ##########################


    /// ##########################
    ///     Public lifecycle
    /// ##########################
    public async Task StartAsync(Model? model, string modelsPath)
    {
        if (Status is ServerStatus.Online or ServerStatus.Starting)
            return;

        // Without a model llama-server would start empty, report healthy and fail every request.
        if (model is null)
        {
            StartError = string.IsNullOrWhiteSpace(CurrentModelName)
                ? "No model assigned."
                : $"Its model '{CurrentModelName}' isn't in the model list.";
            Log.LogWarning("[{Server}] not started: {Reason}", Name, StartError);
            return;
        }

        StartError = null;
        Status = ServerStatus.Starting;
        Interlocked.Increment(ref lifecycle);
        _modelsPath = modelsPath;
        serverDir  = Paths.PersistentData;
        ActiveModel = model;

        Log.LogInformation("[{Server}] Preparing to start...", Name);

        if (model is not null)
        {
            await EnsureModelFilesAsync(model);
            // So the active model carries what it supports.
            model.RefreshDownloadedState(modelsPath);
        }

        // A quantized V cache needs Flash Attention, which some models can't use.
        int[] vLadder = new[] { 4, 8, 16 }.Where(q => q >= KvCacheQuantV).DefaultIfEmpty(16).ToArray();
        int bootedV = vLadder[^1];

        for (int i = 0; i < vLadder.Length; i++)
        {
            if (i > 0)
            {
                Log.LogWarning("[{Server}] Startup failed with V cache {Prev} — stepping up to {Next}...",
                    Name, KvQuantLabel(vLadder[i - 1]), KvQuantLabel(vLadder[i]));
                KillProcess();
                Status = ServerStatus.Starting;
            }

            try
            {
                Launch(model, vQuantOverride: vLadder[i]);
                await WaitUntilReadyAsync();
                bootedV = vLadder[i];
                // Booted on this rung.
                break;
            }
            catch (Exception) when (i < vLadder.Length - 1)
            {
                // Not the last rung, so the loop steps up to a less compressed V quant.
            }
        }

        Status = ServerStatus.Online;
        Log.LogInformation("[{Server}] Online (PID {Pid}, K{K}/V {V}).", Name, Pid, KvQuantLabel(KvCacheQuantK), KvQuantLabel(bootedV));
        if (llamaProcess is { } running)
            _ = WatchForCrashAsync(running);
    }
    /// ##########################


    /// ##########################
    ///     Crash recovery
    /// ##########################
    private static readonly TimeSpan[] crashBackoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];
    // Within crashWindow, then it stays down.
    private const int MAX_CRASHES = 5;
    private static readonly TimeSpan crashWindow = TimeSpan.FromMinutes(15);
    private readonly List<DateTime> crashes = new();
    // Bumped by every start and stop, so a pending restart can tell it was overtaken.
    private int lifecycle;

    // Only when it dies on its own, never after a deliberate stop.
    private async Task WatchForCrashAsync(Process watched)
    {
        try { await watched.WaitForExitAsync(); } catch { return; }
        // Stopped, restarted or changed on purpose.
        if (!ReferenceEquals(watched, llamaProcess) || Status != ServerStatus.Online)
            return;

        int code = -1;
        try { code = watched.ExitCode; } catch { }
        Model? model = ActiveModel;
        Log.LogError("[{Server}] llama-server exited unexpectedly (exit code {Code}); see Logs/llama-{Server}.log.", Name, code, Name);
        KillProcess();
        Status = ServerStatus.Offline;

        DateTime now = DateTime.UtcNow;
        crashes.RemoveAll(t => now - t > crashWindow);
        crashes.Add(now);
        if (crashes.Count > MAX_CRASHES || model is null)
        {
            StartError = $"llama-server crashed {crashes.Count} times in {crashWindow.TotalMinutes:0} minutes; not restarting. See Logs/llama-{Name}.log.";
            Log.LogError("[{Server}] {Reason}", Name, StartError);
            return;
        }

        TimeSpan wait = crashBackoff[Math.Min(crashes.Count - 1, crashBackoff.Length - 1)];
        StartError = $"llama-server crashed (exit code {code}); restarting in {wait.TotalSeconds:0} s.";
        Log.LogWarning("[{Server}] Restarting in {Seconds} s (crash {N} in the last {Minutes} min).", Name, wait.TotalSeconds, crashes.Count, crashWindow.TotalMinutes);
        int before = lifecycle;
        await Task.Delay(wait);
        // Someone started, stopped or changed it meanwhile.
        if (lifecycle != before || Status != ServerStatus.Offline)
            return;

        try { await StartAsync(model, _modelsPath); }
        catch (Exception ex)
        {
            StartError = $"Restart after a crash failed: {ex.Message}";
            Status = ServerStatus.Offline;
            Log.LogError("[{Server}] {Reason}", Name, StartError);
        }
    }

    public void Stop()
    {
        Status = ServerStatus.Stopping;
        Interlocked.Increment(ref lifecycle);
        Log.LogInformation("[{Server}] Stopping...", Name);

        KillProcess();
        ActiveModel = null;
        Status = ServerStatus.Offline;
        Log.LogInformation("[{Server}] Stopped.", Name);
    }

    // So a restart can reuse the server's state.
    private void KillProcess()
    {
        if (llamaProcess is not null && !llamaProcess.HasExited)
        {
            llamaProcess.Kill(entireProcessTree: true);
            llamaProcess.WaitForExit(5000);
        }

        llamaProcess?.Dispose();
        llamaProcess = null;
        Pid = -1;

        llamaLog?.Dispose();
        llamaLog = null;
    }

    public async Task RestartAsync()
    {
        Model? model = ActiveModel;
        string modelPath = _modelsPath;
        Stop();
        await StartAsync(model, modelPath);
    }

    public async Task ChangeModelAsync(Model newModel, string modelsPath)
    {
        Log.LogInformation("[{Server}] Changing model to {Model}...", Name, newModel.Name);
        await WaitForIdleAsync();
        Stop();
        await StartAsync(newModel, modelsPath);
    }

    public void Dispose() => Stop();

    private static void KillPortOwner(int port)
    {
        try
        {
            ProcessStartInfo info = new()
            {
                FileName               = "bash",
                Arguments              = $"-c \"lsof -ti:{port} | xargs kill -9 2>/dev/null; true\"",
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
            };
            Process.Start(info)?.WaitForExit(3000);
        }
        catch { }
    }
    /// ##########################


    /// ##########################
    ///     Model file download
    /// ##########################
    // So every model is present before any server launches.
    public async Task EnsureModelsAsync(Model? model, string modelsPath)
    {
        _modelsPath = modelsPath;
        if (model is not null)
            await EnsureModelFilesAsync(model);
    }

    private async Task EnsureModelFilesAsync(Model model)
    {
        // A split model downloads every part next to the first; llama.cpp finds them from it.
        List<string> urls = Model.SplitParts(model.DownloadLink), files = Model.SplitParts(model.Path);
        if (urls.Count == files.Count)
            for (int i = 0; i < urls.Count; i++)
                await EnsureFileAsync(urls[i], files[i]);
        else
            await EnsureFileAsync(model.DownloadLink, model.Path);

        if (VisionEnabled && !string.IsNullOrWhiteSpace(model.MmprojDownloadLink))
            await EnsureFileAsync(model.MmprojDownloadLink, model.MmprojPath);
    }

    private async Task EnsureFileAsync(string url, string filename)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        string dest = Path.Combine(_modelsPath, filename);
        if (File.Exists(dest))
        {
            Log.LogInformation("[{Server}] Model file exists: {File}", Name, filename);
            return;
        }

        Log.LogInformation("[{Server}] Downloading {File}...", Name, filename);
        // A model path with a subdirectory needs its own parent created.
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

        using HttpClient hc = new() { Timeout = Timeout.InfiniteTimeSpan };
        hc.DefaultRequestHeaders.Add("User-Agent", "ARI/1.0");

        using HttpResponseMessage resp = await hc.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();

        long? total = resp.Content.Headers.ContentLength;
        string temp = dest + ".tmp";
        int lastPct = -1;
        long downloaded = 0;
        DownloadProgress progress = new() { File = filename, TotalBytes = total ?? 0 };
        Download = progress;
        long speedMark = 0;
        DateTime speedAt = DateTime.UtcNow;

        try
        {
            await using Stream src = await resp.Content.ReadAsStreamAsync();
            await using Stream dst = File.Create(temp);
            byte[] buf = new byte[81920];
            int read;

            while ((read = await src.ReadAsync(buf)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, read));
                downloaded += read;
                progress.DoneBytes = downloaded;

                // About 2 seconds, so the estimate follows the connection without jumping.
                double window = (DateTime.UtcNow - speedAt).TotalSeconds;
                if (window >= 2)
                {
                    progress.BytesPerSec = (long)((downloaded - speedMark) / window);
                    speedMark = downloaded;
                    speedAt = DateTime.UtcNow;
                }

                if (total > 0)
                {
                    int pct = (int)(downloaded * 100 / total.Value);
                    if (pct != lastPct && pct % 5 == 0)
                    {
                        Log.LogInformation("[{Server}] {File}: {Pct}% ({MB:F0} MB)", Name, filename, pct, downloaded / 1_048_576.0);
                        lastPct = pct;
                    }
                }
            }

            File.Move(temp, dest, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp))
                File.Delete(temp);
            throw;
        }
        finally
        {
            Download = null;
        }

        Log.LogInformation("[{Server}] Download complete: {File}", Name, filename);
    }
    /// ##########################


    /// ##########################
    ///     Process management
    /// ##########################
    private void Launch(Model? model, int? vQuantOverride = null)
    {
        KillPortOwner(Port);
        string kvQuantK = KvQuantLabel(KvCacheQuantK);
        string kvQuantV = KvQuantLabel(vQuantOverride ?? KvCacheQuantV);

        bool jinja = model?.Jinja ?? true;
        bool mtp = (model?.MTP ?? false) && MtpDraftMax > 0;
        // llama-server deprecated repeating --dry-sequence-breaker.
        string[] defaultBreakers = { "\n", ":", "\"", "*" };
        string breakers =
            DrySequenceBreakers.Length == 0 ? "--dry-sequence-breaker none" :
            DrySequenceBreakers.SequenceEqual(defaultBreakers) ? "" :
            $"--dry-sequence-breaker \"{string.Join(",", DrySequenceBreakers.Select(b => b.Replace("\\", "\\\\").Replace("\"", "\\\"")))}\"";

        List<string> args = new()
        {
            model is not null ? $"-m \"{Path.Combine(_modelsPath, model.Path)}\"" : "",
            VisionEnabled && model?.MmprojPath is { Length: > 0 }
                ? $"--mmproj \"{Path.Combine(_modelsPath, model.MmprojPath)}\""
                : "",
            mtp ? $"--spec-type draft-mtp --spec-draft-n-max {MtpDraftMax}" + (MtpDraftPMin > 0 ? $" --spec-draft-p-min {MtpDraftPMin:F2}" : "") : "",
            "--flash-attn on",
            // Prompt processing is the dominant cost of the coding pipeline.
            $"-b 4096 -ub {Math.Clamp(UBatch, 64, 4096)}",
            $"--cache-type-k {kvQuantK} --cache-type-v {kvQuantV}",
            $"-c {ContextSize}",
            // On the hybrid-SSM models these bound the RAM checkpoints take.
            $"--ctx-checkpoints {CtxCheckpoints}",
            // At the default 8192 spacing an early change could fall back to a full re-prefill.
            "--checkpoint-min-step 1024",
            $"--cache-ram {CacheRamMib}",
            "--n-predict -1",
            $"--temp {Temperature:F2} --top-p {TopP:F2} --top-k {TopK} --min-p {MinP:F2}",
            $"--top-n-sigma {TopNSigma:F2} --typical-p {TypicalP:F2}",
            $"--xtc-probability {XtcProbability:F2} --xtc-threshold {XtcThreshold:F2}",
            $"--dynatemp-range {DynatempRange:F2} --dynatemp-exp {DynatempExp:F2}",
            $"--repeat-last-n {RepeatLastN} --repeat-penalty {RepeatPenalty:F2}",
            $"--presence-penalty {PresencePenalty:F2} --frequency-penalty {FrequencyPenalty:F2}",
            $"--dry-multiplier {DryMultiplier:F2} --dry-base {DryBase:F2} --dry-allowed-length {DryAllowedLength} --dry-penalty-last-n {Math.Max(0, DryPenaltyLastN)}",
            breakers,
            $"--mirostat {Mirostat} --mirostat-lr {MirostatLr:F2} --mirostat-ent {MirostatEnt:F2}",
            $"--seed {Seed}",
            // --jinja is still required with a custom template.
            jinja && model?.ChatTemplatePath is { Length: > 0 } tmpl
                ? $"--jinja --chat-template-file \"{Path.Combine(serverDir, tmpl)}\""
                : jinja ? "--jinja" : "",
            // Thinking is capped by the server, so the chain of thought is separated out.
            model?.SupportsThinking == true ? "--reasoning-format deepseek" : "",
            // The server splices it at whatever token trips the budget, which lands mid-word.
            $"-np {ParallelSlots} -ngl 99 --port {Port}",
            "--host 127.0.0.1",
            // The last safety net for a request that overflows despite compaction.
            "--context-shift",
            UnifiedCache ? "--kv-unified --cache-reuse 256" : "",
            UnifiedCache && !CacheIdleSlots ? "--no-cache-idle-slots" : "",
        };

        args.RemoveAll(string.IsNullOrWhiteSpace);

        // Its output is very verbose.
        llamaProcess = Process.Start(new ProcessStartInfo(Shared.LlamaServer, string.Join(" ", args))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new Exception($"[{Name}] Failed to start llama-server process.");

        Directory.CreateDirectory(Paths.Logs);
        llamaLog = new StreamWriter(Path.Combine(Paths.Logs, $"llama-{Name}.log"), append: false) { AutoFlush = true };
        llamaProcess.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (llamaLog) llamaLog.WriteLine(e.Data); };
        llamaProcess.ErrorDataReceived  += (_, e) => { if (e.Data is not null) lock (llamaLog) llamaLog.WriteLine(e.Data); };
        llamaProcess.BeginOutputReadLine();
        llamaProcess.BeginErrorReadLine();

        Pid = llamaProcess.Id;
        Log.LogInformation("[{Server}] llama-server started (PID {Pid}).", Name, Pid);
    }

    private async Task WaitUntilReadyAsync()
    {
        Log.LogInformation("[{Server}] Waiting for llama-server to come online...", Name);

        using HttpClient hc = new();
        DateTime timeout = DateTime.UtcNow.AddMinutes(3);

        while (DateTime.UtcNow < timeout)
        {
            if (llamaProcess?.HasExited == true)
                throw new Exception($"[{Name}] llama-server exited unexpectedly during startup.");

            try
            {
                HttpResponseMessage resp = await hc.GetAsync($"{FullEndpoint}/health");
                if (resp.IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException) { }

            await Task.Delay(HEALTH_CHECK_POLL_INTERVAL_MS);
        }

        throw new Exception($"[{Name}] llama-server did not come online within 3 minutes.");
    }

    private async Task WaitForIdleAsync(int timeoutSeconds = 60)
    {
        using HttpClient hc = new();
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                HttpResponseMessage resp = await hc.GetAsync($"{FullEndpoint}/slots");
                if (resp.IsSuccessStatusCode)
                {
                    string body = await resp.Content.ReadAsStringAsync();
                    using JsonDocument doc = JsonDocument.Parse(body);
                    bool allIdle = true;
                    foreach (JsonElement slot in doc.RootElement.EnumerateArray())
                        if (slot.GetProperty("state").GetInt32() != 0)
                        {
                            allIdle = false;
                            break;
                        }
                    if (allIdle)
                        return;
                }
            }
            catch { return; }

            await Task.Delay(IDLE_CHECK_POLL_INTERVAL_MS);
        }

        Log.LogWarning("[{Server}] Timed out waiting for idle — forcing shutdown.", Name);
    }
    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    private static string KvQuantLabel(int bits) => bits switch
    {
        4 => "q4_0",
        8 => "q8_0",
        _ => "f16",
    };
    /// ##########################
}

public sealed class DownloadProgress
{
    public string File { get; init; } = "";
    public long TotalBytes { get; init; }
    public long DoneBytes { get; set; }
    public long BytesPerSec { get; set; }
}
