using ARI.Common;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

public enum ServerStatus { Offline, Starting, Online, Stopping }

/// <summary>A named parallel slot on a server. Agents are assigned to slots (not servers directly) —
/// the slot's ContextLimit is the ONLY source of context-window truth an agent has (Agent.BudgetContext
/// derives from this); an agent's own config never states its own context size. The slot's position in
/// Server.Slots is its numeric id_slot, resolved at bind time — renaming/reordering is safe, deleting
/// one out from under a bound agent is not (the agent falls back to unbound-slot behaviour).</summary>
public class NamedSlot
{
    [JsonPropertyName("id")]           public Guid   Id           { get; init; } = Guid.NewGuid();
    [JsonPropertyName("name")]         public string Name         { get; set; } = "";
    [JsonPropertyName("contextLimit")] public int    ContextLimit { get; set; } = 8192;

    /// <summary>Slots that share a pool are interchangeable lanes: a conversation bound to one of them is given the least
    /// busy lane in the pool when it starts, keeps that lane, and so can run alongside conversations on the others. Give
    /// the lanes of a pool the same context limit. Empty = a lane of its own (an agent always uses this exact slot).</summary>
    [JsonPropertyName("pool")]        public string? Pool         { get; set; }
}

/// <summary>
/// A single llama-server instance. Config properties are persisted in PersistentData;
/// runtime state (Status, Pid, ActiveModel) lives only while ARI is running.
/// Call StartAsync to boot the process; the server then self-manages via Stop/Restart/ChangeModel.
/// </summary>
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

    /// <summary>The server's whole context (llama-server -c), shared by its slots. Saved as "contextSize", the name the control panel
    /// and the API use.</summary>
    [JsonPropertyName("contextSize")]
    public int ContextSize { get => contextSize; set { contextSize = value; contextSizeRead = true; } }
    private int contextSize = 32768;
    private bool contextSizeRead;

    /// <summary>Configs written before the rename call it "kvCache". Read so they keep their size (never written back; "contextSize" wins
    /// when a file has both). Without this an old Servers.json silently fell back to 32768.</summary>
    [JsonPropertyName("kvCache"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LegacyKvCache { get => 0; set { if (value > 0 && !contextSizeRead) contextSize = value; } }

    [JsonPropertyName("kvCacheQuantK")]
    public int KvCacheQuantK { get; set; } = 4;

    [JsonPropertyName("kvCacheQuantV")]
    public int KvCacheQuantV { get; set; } = 4;

    // Named, user-managed slots (create/rename/delete in the control panel). The list IS the source of
    // truth for how many parallel streams this server runs — -np is derived from its length, never set
    // independently. A fresh server seeds one "Default" slot covering the full context.
    [JsonPropertyName("slots")]
    public List<NamedSlot> Slots { get; set; } = new() { new NamedSlot { Name = "Default", ContextLimit = 32768 } };

    [JsonIgnore]
    public int ParallelSlots => Math.Max(1, Slots.Count);
    /// ##########################


    /// ##########################
    ///     Lanes
    /// ##########################
    // A pooled slot is a lane of its own: one request at a time per lane, but lanes run side by side (llama-server
    // batches them). Slots without a pool keep the old behaviour, sharing the server's single queue.

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, LLMQueue> laneQueues = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> laneLoad = new();
    private int laneTurn;

    internal LLMQueue QueueForLane(NamedSlot lane) => laneQueues.GetOrAdd(lane.Id, _ => new LLMQueue());

    /// <summary>Requests currently running or queued on a lane.</summary>
    internal int LaneLoad(NamedSlot lane) => laneLoad.TryGetValue(lane.Id, out int n) ? n : 0;
    internal void LaneBusy(NamedSlot lane, int delta) => laneLoad.AddOrUpdate(lane.Id, Math.Max(0, delta), (_, n) => Math.Max(0, n + delta));

    /// <summary>The lane a conversation uses for a slot's pool: the one it already has, else the least busy lane in the
    /// pool (round robin on a tie), kept for the rest of the conversation. A slot with no pool is its own lane.</summary>
    internal NamedSlot LaneFor(NamedSlot basis, System.Collections.Concurrent.ConcurrentDictionary<string, Guid> assigned)
    {
        if (string.IsNullOrWhiteSpace(basis.Pool))
            return basis;
        string pool = basis.Pool.Trim();
        List<NamedSlot> lanes = Slots.Where(s => string.Equals(s.Pool?.Trim(), pool, StringComparison.OrdinalIgnoreCase)).ToList();
        if (lanes.Count <= 1)
            return basis;
        if (assigned.TryGetValue(pool, out Guid id) && lanes.FirstOrDefault(s => s.Id == id) is { } kept) return kept;
        int start = Interlocked.Increment(ref laneTurn);
        NamedSlot pick = Enumerable.Range(0, lanes.Count).Select(i => lanes[(start + i) % lanes.Count]).MinBy(LaneLoad)!;
        assigned[pool] = pick.Id;
        return pick;
    }

    /// <summary>Slots an agent has named for itself (Voice, say). Agents bound only to the server never use these.</summary>
    internal readonly HashSet<Guid> Held = new();

    /// <summary>The slots an agent bound only to this server may take turns on: every slot nobody holds.</summary>
    internal List<NamedSlot> FreeLanes() { lock (Held) return Slots.Where(s => !Held.Contains(s.Id)).ToList(); }

    /// <summary>The slot for this turn of a conversation whose agent is bound to the server, not a slot. It keeps the slot it had
    /// (its prompt is cached there) while that slot is idle and big enough; otherwise it takes the smallest idle slot it fits in;
    /// with none idle, it waits on the least busy slot it fits in. <paramref name="needed"/> is the turn's size in tokens.</summary>
    internal NamedSlot? PickLane(System.Collections.Concurrent.ConcurrentDictionary<string, Guid> assigned, int needed)
    {
        List<NamedSlot> lanes = FreeLanes();
        if (lanes.Count == 0)
            return null;
        string key = "server:" + Id;
        List<NamedSlot> fits = lanes.Where(l => l.ContextLimit >= needed).ToList();
        // too big for any: the biggest, and compaction trims it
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

    /// <summary>The slot this conversation last used on this server, if its agent floats across slots.</summary>
    internal NamedSlot? AssignedLane(System.Collections.Concurrent.ConcurrentDictionary<string, Guid> assigned) =>
        assigned.TryGetValue("server:" + Id, out Guid id) ? Slots.FirstOrDefault(s => s.Id == id) : null;

    /// <summary>True when this slot shares a pool with at least one other slot, so its requests queue per lane.</summary>
    internal bool IsPooled(NamedSlot slot) =>
        !string.IsNullOrWhiteSpace(slot.Pool) && Slots.Count(s => string.Equals(s.Pool?.Trim(), slot.Pool.Trim(), StringComparison.OrdinalIgnoreCase)) > 1;

    /// <summary>Sum of every slot's ContextLimit — may legitimately exceed ContextSize (not all slots
    /// peak at once under kv-unified's shared pool), but the UI should warn when it does.</summary>
    [JsonIgnore]
    public int TotalAllocatedContext => Slots.Sum(s => s.ContextLimit);

    /// <summary>Model this server loads on startup — matches Model.Name in PersistentData.</summary>
    [JsonPropertyName("currentModelName")]
    public string? CurrentModelName { get; set; }

    [JsonPropertyName("bootStartup")]
    public bool BootStartup { get; set; } = true;

    [JsonPropertyName("unifiedCache")]
    public bool UnifiedCache { get; set; } = false;

    /// <summary>Load the model's multimodal projector (--mmproj). Off by default: vision costs RAM
    /// the coding/dialogue path never uses, and on unified memory that competes with weights + KV.</summary>
    [JsonPropertyName("visionEnabled")]
    public bool VisionEnabled { get; set; } = false;

    /// <summary>Max context checkpoints per slot (--ctx-checkpoints). On the hybrid-SSM Qwen3.6 models a
    /// checkpoint is the ONLY rollback anchor a divergent prompt can restore from (KV shifting is
    /// unsupported), but each one costs 75+ MiB of the shared pool. With a byte-stable prompt prefix,
    /// divergences are rare and near the tail, so a handful per slot suffices. Default 32 matches
    /// llama-server's own default — a server that doesn't set this keeps today's behaviour.</summary>
    [JsonPropertyName("ctxCheckpoints")]
    public int CtxCheckpoints { get; set; } = 32;

    /// <summary>Host prompt-cache ceiling in MiB (--cache-ram). Caps the RAM used to stash idle slot
    /// states for exact-prefix reuse across turns. Default 8192 matches llama-server; lower it on a
    /// memory-tight multi-server box so the cache doesn't compete with weights + KV for wired memory.</summary>
    [JsonPropertyName("cacheRamMib")]
    public int CacheRamMib { get; set; } = 8192;

    /// <summary>Physical batch size for reading a prompt in (-ub). 2048 suits big discrete GPUs; Apple Silicon usually reads
    /// prompts as fast or faster at 512–1024, so a Mac server can set it lower. The logical batch (-b) stays at 4096.</summary>
    [JsonPropertyName("ubatch")]
    public int UBatch { get; set; } = 2048;

    /// <summary>MTP drafting: most tokens to draft per step (--spec-draft-n-max). Only used for MTP models. 0 turns MTP off for this
    /// server even when the model file has an MTP head (some models carry one that doesn't work, and drafting with two slots can crash
    /// llama-server).</summary>
    [JsonPropertyName("mtpDraftMax")]
    public int MtpDraftMax { get; set; } = 3;

    /// <summary>MTP drafting: only draft while the head is at least this confident (--spec-draft-p-min).
    /// Unset (0) drafts every step, and on prose the verification overhead of rejected drafts makes decoding
    /// slower than not drafting (measured on Qwen3.8-27B Q6: 13 t/s vs 18 t/s plain). 0.9 measured +6% prose,
    /// +12% code.</summary>
    [JsonPropertyName("mtpDraftPMin")]
    public double MtpDraftPMin { get; set; } = 0;

    /// <summary>Let llama-server save and clear a slot's KV whenever ANOTHER slot starts a task
    /// (--cache-idle-slots, its default under unified KV). Off here: every background agent task would
    /// otherwise wipe the foreground chat's cache, and on the hybrid-SSM models a cleared slot can only
    /// come back from the host cache when the new prompt is an exact extension of the saved one — a
    /// divergent prompt re-prefills from zero (measured: 0 of 4310 tokens reused, 20s, vs 3924 reused).</summary>
    [JsonPropertyName("cacheIdleSlots")]
    public bool CacheIdleSlots { get; set; } = false;
    /// ##########################


    /// ##########################
    ///     Sampler defaults (the catch-all every agent falls back to)
    /// ##########################
    // Non-nullable — a server's sampler settings are never "blank"; they seed from llama.cpp's own
    // binary defaults on creation (see llama-server --help) and are always concrete from then on. An
    // agent may override any of these individually via its own nullable fields, gated by
    // OverrideSamplerSettings; when that's off (or a given field is left blank even with it on), the
    // agent falls through to whatever's here. This is the ONLY place that fallback bottoms out —
    // there is no further fallback to "let llama.cpp decide" by omitting the param.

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

    /// <summary>Live progress of a model file this server is downloading, or null when it isn't downloading.
    /// Read by the control panel so it can show "Downloading model" with a bar instead of just "Starting".</summary>
    [JsonIgnore] public DownloadProgress? Download { get; private set; }

    /// <summary>Why this server isn't running, when it refused to start (e.g. no model assigned). Cleared by the next
    /// successful start attempt. Shown on the server's card and in chat errors.</summary>
    [JsonIgnore] public string? StartError { get; private set; }

    [JsonIgnore] public string FullEndpoint => $"{Endpoint}:{Port}";

    /// <summary>True while this server's llama-server process is alive. False after Stop() or if it
    /// was never started — used to avoid attempting work (e.g. a dream turn) against a server the
    /// user has deliberately stopped instead of failing with a connection error and retrying.</summary>
    [JsonIgnore] public bool IsRunning => llamaProcess is not null && !llamaProcess.HasExited;
    /// ##########################


    /// ##########################
    ///     Internals
    /// ##########################
    private ILogger? _logger;
    private Process? llamaProcess;
    private StreamWriter? llamaLog;   // llama-server's own output — kept out of ARI's console/log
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

        // Without a model llama-server would start empty, report healthy and answer every request with
        // "model 'local' not found" — a server that looks Online but can't serve anything. Refuse instead.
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
            // Detect KvArch + SupportsReasoningEffort now the file is on disk, so the active model carries
            // the reasoning-effort flag read at request time in Agent.BuildRequest.
            model.RefreshDownloadedState(modelsPath);
        }

        // V-cache quantization step-up ladder. A quantized V cache requires Flash Attention, which
        // some models/backends can't use (e.g. hybrid linear-attention models on Metal). Start at the
        // requested V quant and step toward less compression (q4_0 → q8_0 → f16) until the server
        // boots; f16 needs no Flash Attention, so it always succeeds. K stays at its configured quant.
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
                break;                                          // booted on this rung
            }
            catch (Exception) when (i < vLadder.Length - 1)
            {
                // not the last rung — loop steps up to the next, less-compressed V quant
            }
        }

        Status = ServerStatus.Online;
        Log.LogInformation("[{Server}] Online (PID {Pid}, K{K}/V {V}).", Name, Pid, KvQuantLabel(KvCacheQuantK), KvQuantLabel(bootedV));
        if (llamaProcess is { } running) _ = WatchForCrashAsync(running);
    }
    /// ##########################


    /// ##########################
    ///     Crash recovery
    /// ##########################
    private static readonly TimeSpan[] crashBackoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];
    private const int MAX_CRASHES = 5;                                       // within crashWindow, then it stays down
    private static readonly TimeSpan crashWindow = TimeSpan.FromMinutes(15);
    private readonly List<DateTime> crashes = new();
    private int lifecycle;                                                   // bumped by every start and stop, so a pending restart can tell it was overtaken

    /// <summary>Restarts llama-server when it dies on its own (a crash inside llama.cpp, killed for memory), never when ARI stopped
    /// it: <see cref="Stop"/> replaces <see cref="llamaProcess"/> and moves the status off Online first, so an exit then is ignored. Waits
    /// longer after each crash, and after <see cref="MAX_CRASHES"/> in <see cref="CRASH_WINDOW"/> leaves it down with the reason on
    /// its card, so a model that can't run doesn't restart forever.</summary>
    private async Task WatchForCrashAsync(Process watched)
    {
        try { await watched.WaitForExitAsync(); } catch { return; }
        // stopped, restarted or changed on purpose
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
        // someone started, stopped or changed it meanwhile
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

    /// <summary>Terminate and dispose the llama-server process without touching server state
    /// (Status/ActiveModel) — used by Stop() and by the startup KV-fallback retry.</summary>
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
    /// <summary>Download this server's model files (weights + optional mmproj) if missing, WITHOUT
    /// launching the process. Lets the module gate every boot server's download before ANY server
    /// comes online, so no server starts serving while another is still fetching. Idempotent and safe
    /// to call again before StartAsync — EnsureFileAsync no-ops when the file already exists.</summary>
    public async Task EnsureModelsAsync(Model? model, string modelsPath)
    {
        _modelsPath = modelsPath;
        if (model is not null)
            await EnsureModelFilesAsync(model);
    }

    private async Task EnsureModelFilesAsync(Model model)
    {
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
        // Create the file's OWN parent dir, not just the models root — a model whose path has a
        // subdirectory (e.g. "Qwen3.5-9B/model.gguf") needs that subdir to exist before File.Create,
        // or the download throws DirectoryNotFoundException. CreateDirectory is recursive, so this
        // covers the models root too.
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

                // Speed over roughly the last 2 seconds, so the estimate follows the connection without jumping around.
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
        // V quant comes from the startup step-up ladder (see StartAsync): a quantized V cache needs
        // Flash Attention, so when a model can't use FA the ladder steps to a less-compressed V until
        // it boots. vQuantOverride is the rung being attempted; null uses the configured value.
        string kvQuantV = KvQuantLabel(vQuantOverride ?? KvCacheQuantV);

        bool jinja = model?.Jinja ?? true;
        bool mtp = (model?.MTP ?? false) && MtpDraftMax > 0;
        // llama-server deprecated repeating --dry-sequence-breaker (comma-separated now); the default
        // set itself contains raw '"' and '\n', which mangle a shell-joined argument string either way.
        // Cheapest correct fix: omit the flag entirely for the default set (llama.cpp's own built-in
        // default is identical, so behaviour is unchanged) — only emit it, comma-joined and escaped,
        // when actually customised away from the default.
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
            // Larger physical/logical batch speeds prompt-processing — the dominant cost of the coding
            // pipeline (one sweep over the MoE expert weights per ub prompt tokens). ub is capped at 2048:
            // 4096 OOMs the Metal backend MID-PREFILL (kIOGPUCommandBufferCallbackErrorOutOfMemory) even
            // with the KV pool at 160k, and a mid-prefill OOM wedges llama-server until it is restarted —
            // the startup V-quant ladder cannot catch it because boot succeeds.
            $"-b 4096 -ub {Math.Clamp(UBatch, 64, 4096)}",
            $"--cache-type-k {kvQuantK} --cache-type-v {kvQuantV}",
            $"-c {ContextSize}",
            // Checkpoint + host-cache caps (see CtxCheckpoints/CacheRamMib). On the hybrid-SSM models
            // these bound the per-slot rollback state and the cross-turn prompt cache — the two biggest
            // discretionary RAM draws once several slots run in parallel.
            $"--ctx-checkpoints {CtxCheckpoints}",
            // Default spacing is 8192 tokens, so a change anywhere before the newest message could fall back to the
            // start of the prompt. Closer checkpoints keep re-reads to the changed part (hybrid models can't rewind).
            "--checkpoint-min-step 1024",
            $"--cache-ram {CacheRamMib}",
            "--n-predict -1",
            // Sampler defaults for this server — the catch-all every agent falls back to when it has no
            // override (or OverrideSamplerSettings is off). Always concrete, never omitted.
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
            // Custom template file takes priority over the model's built-in template. --jinja is still
            // required when using --chat-template-file so the engine accepts arbitrary templates rather
            // than only the built-in named set.
            jinja && model?.ChatTemplatePath is { Length: > 0 } tmpl
                ? $"--jinja --chat-template-file \"{Path.Combine(serverDir, tmpl)}\""
                : jinja ? "--jinja" : "",
            // Reasoning: separate the chain-of-thought into message.reasoning_content, and — since thinking
            // is budgeted PER-REQUEST via `thinking_budget_tokens` — leave the server budget unset (never pass
            // --reasoning-budget, which would disable per-request overrides). The budget-message is injected
            // before the forced end-of-thinking so a budgeted turn wraps up its thought instead of being chopped.
            model?.SupportsThinking == true ? "--reasoning-format deepseek" : "",
            // No --reasoning-budget-message: the server splices it at whatever token trips the budget,
            // which lands mid-word and mid-decision ("Maybe" + message, while still choosing a search).
            // ARI now enforces the budget itself and steers at a sentence boundary — see Agent.ProcessDelta.
            $"-np {ParallelSlots} -ngl 99 --port {Port}",
            "--host 127.0.0.1",
            // Last-resort safety net for a request that overflows its slot's context despite compaction
            // (e.g. a non-compacting agent) — costs nothing until it actually triggers (see design notes).
            "--context-shift",
            UnifiedCache ? "--kv-unified --cache-reuse 256" : "",
            UnifiedCache && !CacheIdleSlots ? "--no-cache-idle-slots" : "",
        };

        args.RemoveAll(string.IsNullOrWhiteSpace);

        // Redirect llama-server's (very verbose) output to its own file instead of letting it inherit
        // ARI's stdout — otherwise it floods the console window and any captured log. Draining the
        // pipes is also required, or llama-server blocks once the OS buffer fills.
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

/// <summary>Snapshot of one model file download, updated as bytes arrive.</summary>
public sealed class DownloadProgress
{
    public string File { get; init; } = "";
    public long TotalBytes { get; init; }
    public long DoneBytes { get; set; }
    public long BytesPerSec { get; set; }
}
