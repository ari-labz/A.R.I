using ARI.Common;
using ARI.Sdk;
using System.Collections.Concurrent;
using System.Diagnostics;
using CommonModules = ARI.Common.Modules;
using ARI.Core.Scripts;
using Dependency = ARI.Core.Scripts.Dependency;
using ARI.LLM;
using ARI.Voice;
using ARI.VoiceSynthesis;
using ARI.API;
using ARI.API.Data;
using ARI.Listener;
using ARI.BrainVault;
using ARI.ImageGen;
using ImageGenDependency = ARI.ImageGen.Dependency;
using ARI.Calendar;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ARI.Core;

public class ARI : BackgroundService, IModuleLifecycle
{
    private const int PLUGIN_STOP_SECONDS = 6;
    private const int FIRST_VOICE_MODULE_PORT = 8021;

    private static readonly string[] knownEngines = ["StyleTTS2", "KokoroRVC", "QwenTTS"];
    private static readonly Dictionary<string, int> modulePorts = new()
    {
        ["StyleTTS2"] = 8021,
        ["KokoroRVC"] = 8027,
        ["QwenTTS"] = 8028,
    };
    // Back-to-back sentences would otherwise start overlapping players that fight for the device (PortAudio -9986).
    private static readonly SemaphoreSlim playLock = new(1, 1);

    private AriConfig config;

    private APIModule? apiModule;
    private VoiceModule? voiceModule;
    private VoiceSynthesisModule? voiceSynthesisModule;
    private ListenerModule? listenerModule;
    private LLMModule? llmModule;
    private CalendarModule? calendarModule;
    private ImageGenModule? imageGenModule;

    private readonly ILoggerFactory loggerFactory;
    private readonly IHostApplicationLifetime lifetime;
    private ILogger logger = Shared.Logger;
    private ITtsSynthesiser? synthesiser;
    private SpeechQueue? speechQueue;
    private bool startupFailed;

    // Kept from startup so a later start from the control panel uses exactly what boot used.
    private PersistentData? persistentData;
    private CancellationToken appStoppingToken;
    private string modelsPath = "";
    private string ariPersistentDir = "";

    // A plugin's long-running receive loop is the one task the host's top-level wait should watch.
    private readonly List<Task> moduleTasks = new();
    // A boot-time start and a control-panel switch must never run the same setup at once. Voice shares the speech engines' gate.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> moduleGates = new();

    public ARI(ILoggerFactory loggerFactory, IHostApplicationLifetime lifetime)
    {
        this.loggerFactory = loggerFactory;
        this.lifetime = lifetime;
        logger = loggerFactory.CreateLogger("ARI.Core");
        Shared.InitialiseLogger(loggerFactory, "ARI.Core");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Startup(stoppingToken); }
        catch (Exception ex)
        {
            startupFailed = true;
            logger.LogCritical("Startup failed: {Error}", ex.Message);
            throw;
        }
    }

    private async Task Startup(CancellationToken stoppingToken)
    {
        appStoppingToken = stoppingToken;
        logger.LogInformation("{Build}", BuildInfo.Summary);
        logger.LogInformation("{Credit}", BuildInfo.CREDIT);
        logger.LogInformation("ARI is starting...");

        ProcessGuard.KillStaleInstances(logger);

        AppDataSeeder.Seed(Paths.AppDataDefaults, Paths.PersistentData);

        config = AriConfig.Load();

        Shared.ResolveDevMode(config.DevMode);
        if (Shared.DevMode)
            logger.LogWarning("DevMode is ON — Engram runs, but against a throwaway copy of the brain; your real brain is untouched this run.");
        else
            logger.LogInformation("DevMode is off — Engram is active.");

        // Before any module can make an LLM call, so no run goes unrecorded.
        SessionRecorder.Configure(config.Recording);

        // Resolved once so every module sees the same absolute paths; an explicit config value always wins.
        config.Modules.VoiceSynthesis.StyleTtsPath = !string.IsNullOrEmpty(config.Modules.VoiceSynthesis.StyleTtsPath)
            ? Paths.ResolveOverride(config.Modules.VoiceSynthesis.StyleTtsPath)
            : Path.Combine(Paths.VoiceModules, "StyleTTS2");

        config.Modules.VoiceSynthesis.VoicesPath = !string.IsNullOrEmpty(config.Modules.VoiceSynthesis.VoicesPath)
            ? Paths.ResolveOverride(config.Modules.VoiceSynthesis.VoicesPath)
            : Paths.Voices;

        config.Modules.VoiceSynthesis.DataDir = Paths.StyleTts2Data;

        // ARI's own Python is fetched in the background so run_code and the document tools don't wait for it later.
        _ = Task.Run(async () =>
        {
            try { await PythonRuntime.Default(); }
            catch (Exception ex) { logger.LogWarning("Couldn't fetch ARI's Python yet ({Error}); it will be tried again when something needs it.", ex.Message); }
        });
        await Dependency.CheckEspeakNg();
        await Dependency.CheckLlamaCpp();
        // gh is only needed once an account is connected, so it never holds up startup.
        if (GitHubStore.ResolveToken() is not null)
            _ = GhCli.EnsureInstalledAsync();
        Shared.LlamaCppUpdate = Dependency.UpdateLlamaCpp;
        Shared.LlamaCppSetPath = Dependency.SetLlamaCppPath;
        Shared.LlamaCppSuppressUpdates = Dependency.SuppressLlamaCppUpdates;
        Shared.LlamaCppEnableUpdates = Dependency.EnableLlamaCppUpdates;

        persistentData = new PersistentData();

        ariPersistentDir = Paths.PersistentData;

        CommonModules.Register(lifecycle: this);

        modelsPath = !string.IsNullOrEmpty(config.Modules.LLM.ModelsPath)
            ? Paths.ResolveOverride(config.Modules.LLM.ModelsPath)
            : Paths.Models;
        logger.LogInformation("Models folder: {Path}", modelsPath);

        if (config.Modules.LLM.Enabled)
            CreateLlmModule();

        voiceSynthesisModule = new VoiceSynthesisModule();
        CommonModules.Register(voiceSynthesis: voiceSynthesisModule);

        // Before the optional modules, whose first start can spend many minutes installing Python packages.
        if (config.Modules.API.Enabled)
        {
            logger.LogInformation("Web panel module is enabled. Starting on port {Port}...", config.Modules.API.Port);

            apiModule = new APIModule(
                loggerFactory: loggerFactory,
                config: config.Modules.API,
                voiceSynthesisConfig: config.Modules.VoiceSynthesis,
                modelsPath: modelsPath,
                persistentData: persistentData);

            await apiModule.Start(stoppingToken);
        }

        // After the API is up, so their progress shows in the control panel.
        if (llmModule is not null)
            await StartLlmServersAsync();

        // Each sets up its own Python the first time (hundreds of megabytes), so they start in the background and fail alone.
        if (config.Modules.VoiceSynthesis.Enabled || config.Modules.Voice.Enabled)
            InBackground("Voice", async () =>
            {
                if (config.Modules.VoiceSynthesis.Enabled || config.Modules.Voice.Enabled)
                    await StartVoiceSynthesisAsync();
                if (config.Modules.Voice.Enabled && (voiceSynthesisModule?.IsSetupComplete ?? false))
                    await StartVoiceAsync();
            });
        if (config.Modules.Listener.Enabled && llmModule is not null)
            InBackground("Listener", StartListenerAsync);
        if (config.Modules.ImageGen.Enabled)
            InBackground("ImageGen", StartImageGenAsync);

        CompiledPlugins.Host = new PluginHost(loggerFactory, () => llmModule, () => appStoppingToken, moduleTasks.Add);
        await ScriptPlugins.StartAsync();
        // Each MCP server's tools appear as it comes up, so startup doesn't wait for them.
        _ = LLMModule.StartMcpServersAsync();

        if (config.Modules.Calendar.Enabled)
            StartCalendar();

        AutoUpdate.Start(() => llmModule, lifetime, config.Modules.API.Port, logger, stoppingToken);

        logger.LogInformation("ARI is ready.");
        _ = PluginCatalog.WarnIfOutdatedAsync();

        if (moduleTasks.Count > 0)
            await Task.WhenAny(moduleTasks.Concat(new[] { Task.Delay(Timeout.Infinite, stoppingToken) }));
        else
            await Task.Delay(Timeout.Infinite, stoppingToken);
    }


    /// ##########################
    ///     Starting and stopping modules (at boot and from the control panel)
    /// ##########################
    private void CreateLlmModule()
    {
        BrainConfig? brainConfig = config.Modules.Brain?.Enabled == true ? config.Modules.Brain : null;

        logger.LogInformation("Loading agents...");
        llmModule = new LLMModule(
            servers: persistentData!.GetServers().ToList(),
            agentsJsonPath: Path.Combine(Paths.PersistentData, "Agents.json"),
            brainConfig: brainConfig,
            loggerFactory: loggerFactory);
        CommonModules.Register(llm: llmModule);
        logger.LogInformation("Agents loaded.");
    }

    private async Task StartLlmServersAsync()
    {
        logger.LogInformation("Starting LLM servers...");
        await llmModule!.StartServersAsync(persistentData!.GetModels().ToList(), modelsPath);

        foreach (AgentDefinition agent in persistentData.GetAgents())
        {
            llmModule.AssignAgentServer(agent.Name, agent.ServerName);
            if (agent.SlotName is { Length: > 0 })
                llmModule.AssignAgentSlot(agent.Name, agent.SlotName);
        }
    }

    private async Task Gated(string group, Func<Task> work)
    {
        SemaphoreSlim gate = moduleGates.GetOrAdd(group, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try { await work(); }
        finally { gate.Release(); }
    }

    private void InBackground(string group, Func<Task> work) => _ = Task.Run(async () =>
    {
        try { await Gated(group, work); }
        catch (Exception ex) { logger.LogError(ex, "{Module} couldn't start.", group); }
    });

    public async Task<string?> StartModule(string key)
    {
        switch (key)
        {
            case "LLM":
                // Starting from nothing (the setup wizard) works live; stopping needs a restart.
                if (llmModule is not null)
                    return null;
                if (persistentData is null)
                    return "ARI has not finished starting.";

                try
                {
                    CreateLlmModule();
                    await StartLlmServersAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "LLM module failed to start.");
                    llmModule = null;
                    CommonModules.Llm = null;
                    return ex.Message;
                }
                return null;
            case "VoiceSynthesis":
                await Gated("Voice", async () =>
                {
                    if (!(voiceSynthesisModule?.IsSetupComplete ?? false))
                        await StartVoiceSynthesisAsync();
                });
                return voiceSynthesisModule!.IsSetupComplete ? null : "Setup failed — check the server log for details.";
            case "Voice":
                // One switch covers the speech engines and the voices that run on them, so the engines come first.
                await Gated("Voice", async () =>
                {
                    if (!(voiceSynthesisModule?.IsSetupComplete ?? false))
                        await StartVoiceSynthesisAsync();
                    if ((voiceSynthesisModule?.IsSetupComplete ?? false) && voiceModule is null)
                        await StartVoiceAsync();
                });
                if (!(voiceSynthesisModule?.IsSetupComplete ?? false))
                    return "Setup failed — check the server log for details.";
                return voiceModule is not null ? null : "Could not start — check the server log for details.";
            case "Listener":
                if (llmModule is null)
                    return "Listener needs the LLM module, which isn't running.";
                await Gated("Listener", async () =>
                {
                    if (listenerModule is null)
                        await StartListenerAsync();
                });
                return listenerModule is not null ? null : "Could not start — check the server log for details.";
            case "ImageGen":
                await Gated("ImageGen", async () =>
                {
                    if (imageGenModule is null)
                        await StartImageGenAsync();
                });
                return imageGenModule is not null ? null : "Could not start — check the server log for details.";
            case "Calendar":
                StartCalendar();
                return null;
            default:
                return $"{key} requires a restart to start.";
        }
    }

    public async Task<string?> StopModule(string key)
    {
        switch (key)
        {
            case "VoiceSynthesis":
                StopVoiceSynthesis();
                return null;
            case "Voice":
                StopVoice();
                StopVoiceSynthesis();
                return null;
            case "Listener":
                StopListener();
                return null;
            case "ImageGen":
                StopImageGen();
                return null;
            case "Calendar":
                StopCalendar();
                return null;
            default: return $"{key} requires a restart to stop.";
        }
    }

    // An optional module's setup failure must never take the whole server down, at boot or later.

    private async Task StartVoiceSynthesisAsync()
    {
        try
        {
            logger.LogInformation("VoiceSynthesis module is enabled. Installing dependencies...");
            await new VoiceSynthesisSetupService(loggerFactory.CreateLogger("ARI.VoiceSynthesis")).Install();
            voiceSynthesisModule!.MarkSetupComplete();
            logger.LogInformation("VoiceSynthesis ready.");
        }
        catch (Exception ex)
        {
            logger.LogError("VoiceSynthesis setup failed — continuing without voice. {Error}", ex.Message);
            if (ex is SetupException { Hint: { } hint })
                logger.LogError("{Hint}", hint);
        }
    }

    private void StopVoiceSynthesis()
    {
        // The voices can't run without the speech engines.
        if (voiceModule is not null)
            StopVoice();
        voiceSynthesisModule?.MarkSetupIncomplete();
        logger.LogInformation("VoiceSynthesis stopped.");
    }

    private async Task StartVoiceAsync()
    {
        string sttDataDir = config.Modules.VoiceSynthesis.DataDir;
        string voicesPath = config.Modules.VoiceSynthesis.VoicesPath;
        string engine = config.Modules.Voice.DefaultEngine;

        MigrateVoicesDirectory(voicesPath, logger);

        ILogger voiceLogger = loggerFactory.CreateLogger("ARI.Voice");

        // The saved default, then the config's default, then the first voice found.
        string? ResolveModel(string engineName)
        {
            string engineDir = Path.Combine(voicesPath, engineName);
            if (!Directory.Exists(engineDir))
                return null;

            string? candidate = persistentData!.GetDefaultVoiceModel(engineName)
                ?? (config.Modules.Voice.DefaultModels.TryGetValue(engineName, out string? configModel)
                    && !string.IsNullOrWhiteSpace(configModel) ? configModel : null);

            if (candidate is not null && Directory.Exists(Path.Combine(engineDir, candidate)))
                return candidate;

            if (candidate is not null)
                logger.LogWarning("Default voice '{Model}' for {Engine} not found — picking first available.", candidate, engineName);

            return Directory.GetDirectories(engineDir).Select(Path.GetFileName).FirstOrDefault(name => name is not null);
        }

        string? modelName = ResolveModel(engine);
        if (modelName is null)
        {
            logger.LogWarning("Voice module enabled but no voices found for engine '{Engine}' — skipping.", engine);
            return;
        }

        async Task<ITtsSynthesiser?> CreateSynthesiser(string engineName, string model)
        {
            string voiceDir = Path.Combine(voicesPath, engineName, model);
            return await CreateModuleSynthesiser(engineName, voiceDir, sttDataDir, voiceLogger);
        }

        ITtsSynthesiser? engineSynthesiser = await CreateSynthesiser(engine, modelName);
        if (engineSynthesiser is null)
        {
            logger.LogWarning("Voice module enabled but engine '{Engine}' could not be initialised for model '{Model}' — skipping.", engine, modelName);
            return;
        }

        logger.LogInformation("Voice loading model: {Model} (engine: {Engine})", modelName, engine);
        try { await engineSynthesiser.Start(appStoppingToken); }
        catch (Exception ex)
        {
            logger.LogError("Voice module failed to start for model '{Model}' (engine: {Engine}) — falling back to no voice model. Error: {Error}", modelName, engine, ex.Message);
            return;
        }
        synthesiser = engineSynthesiser;
        if (!synthesiser.LoadsOnDemand)
        {
            try { await synthesiser.Warmup(appStoppingToken); }
            catch (Exception ex) { logger.LogError("Voice warmup failed (model may have corrupt weights): {Error}", ex.Message); }
        }
        else if (synthesiser is VoiceModuleSynthesiser onDemand)
        {
            // Started once now so anything it downloads on first use arrives before a conversation needs it.
            _ = Task.Run(async () =>
            {
                try { await onDemand.Prime(appStoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning("Voice engine couldn't be prepared at startup: {Error}", ex.Message); }
            });
        }

        speechQueue = new SpeechQueue(synthesiser, voiceLogger);
        string modulePython = Path.Combine(Paths.VoiceModules, engine, "venv",
            OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python3");
        string pythonPath = File.Exists(modulePython) ? modulePython : await VoiceModulePython.For(Path.Combine(Paths.VoiceModules, engine));
        void WireAudio(SpeechQueue queue) => queue.AudioReady += wav => PlayAudio(wav, pythonPath, voiceLogger);
        WireAudio(speechQueue);

        voiceModule = new VoiceModule(synthesiser, speechQueue, modelName, CreateSynthesiser, WireAudio, voiceLogger);
        CommonModules.Register(voice: voiceModule);
        logger.LogInformation(synthesiser.LoadsOnDemand
            ? "Voice ready (engine loads when needed, stops after {Minutes} min idle; preparing it once now)."
            : "Voice ready (engine stays loaded).", config.Modules.Voice.IdleStopMinutes);
    }

    private void StopVoice()
    {
        speechQueue?.Dispose();
        synthesiser?.Dispose();
        speechQueue = null;
        synthesiser = null;
        voiceModule = null;
        CommonModules.Voice = null;
        logger.LogInformation("Voice stopped.");
    }

    private async Task StartListenerAsync()
    {
        if (llmModule is null)
            throw new InvalidOperationException("Listener needs the LLM module, which isn't running.");

        try
        {
            logger.LogInformation("Listener module is enabled. Installing Whisper worker environment...");
            config.Modules.Listener.ScriptPath = !string.IsNullOrEmpty(config.Modules.Listener.ScriptPath)
                ? Paths.ResolveOverride(config.Modules.Listener.ScriptPath)
                : Paths.ListenerScript;

            // "python3" is the untouched default, so only then does ARI provision its own venv.
            if (config.Modules.Listener.PythonPath == "python3")
                config.Modules.Listener.PythonPath = await new ListenerSetupService(loggerFactory.CreateLogger("ARI.Listener")).Install(config.Modules.Listener.CarefulModel.Length > 0);

            logger.LogInformation("Starting audio hub...");
            listenerModule = new ListenerModule(llmModule, config.Modules.Listener, loggerFactory.CreateLogger("ARI.Listener"));
            listenerModule.Start();
            CommonModules.Register(listener: listenerModule);
            logger.LogInformation("Listener ready (whisper worker running: {Running}).", listenerModule.IsReady);
        }
        catch (Exception ex)
        {
            logger.LogError("Listener setup failed — continuing without voice input. {Error}", ex.Message);
            if (ex is SetupException { Hint: { } hint })
                logger.LogError("{Hint}", hint);
            listenerModule = null;
        }
    }

    private void StopListener()
    {
        listenerModule?.Dispose();
        listenerModule = null;
        CommonModules.Listener = null;
        logger.LogInformation("Listener stopped.");
    }

    private async Task StartImageGenAsync()
    {
        try
        {
            logger.LogInformation("ImageGen module is enabled. Checking ComfyUI...");
            if (config.Modules.ImageGen.IsRemote)
                logger.LogInformation("ImageGen is set to use the ComfyUI at {Url}; nothing to install.", config.Modules.ImageGen.RemoteUrl);
            else
                await ImageGenDependency.Check(config.Modules.ImageGen.ComfyUiPath);

            if (config.Modules.ImageGen.IsRemote || ImageGenDependency.State != InstallState.Unavailable)
            {
                imageGenModule = new ImageGenModule(config.Modules.ImageGen);
                CommonModules.Register(imageGen: imageGenModule);
                if (!config.Modules.ImageGen.IsRemote && config.Modules.ImageGen.IdleSeconds <= 0)
                {
                    await imageGenModule.WarmAsync(appStoppingToken);
                    logger.LogInformation("ImageGen ready (ComfyUI stays loaded).");
                }
                else
                {
                    logger.LogInformation("ImageGen ready (ComfyUI loads when needed).");
                }
            }
            else
            {
                logger.LogWarning("ImageGen unavailable: {Reason}", ImageGenDependency.Reason);
            }
        }
        catch (Exception ex)
        {
            logger.LogError("ImageGen setup failed — continuing without image generation. {Error}", ex.Message);
        }
    }

    private void StopImageGen()
    {
        imageGenModule?.Shutdown();
        imageGenModule = null;
        CommonModules.ImageGen = null;
        logger.LogInformation("ImageGen stopped.");
    }

    private void StartCalendar()
    {
        calendarModule = new CalendarModule(config.Modules.Calendar, ariPersistentDir, loggerFactory.CreateLogger("ARI.Calendar"));
        CommonModules.Register(calendar: calendarModule);
        calendarModule.Start();
    }

    private void StopCalendar()
    {
        calendarModule?.Dispose();
        calendarModule = null;
        CommonModules.Calendar = null;
        logger.LogInformation("Calendar stopped.");
    }

    /// ##########################


    /// ##########################
    ///     Voice engines and playback
    /// ##########################
    // Voices from before engines had their own folders are StyleTTS2 voices.
    private static void MigrateVoicesDirectory(string voicesPath, ILogger logger)
    {
        if (!Directory.Exists(voicesPath))
            return;

        foreach (string dir in Directory.GetDirectories(voicesPath))
        {
            string name = Path.GetFileName(dir);
            if (knownEngines.Contains(name, StringComparer.OrdinalIgnoreCase))
                continue;

            if (File.Exists(Path.Combine(dir, "model.pth")) || File.Exists(Path.Combine(dir, "config.yml")))
            {
                string destination = Path.Combine(voicesPath, "StyleTTS2", name);
                if (Directory.Exists(destination))
                    continue;
                Directory.CreateDirectory(Path.Combine(voicesPath, "StyleTTS2"));
                Directory.Move(dir, destination);
                logger.LogInformation("[Voice] Migrated voice '{Name}' → Voices/StyleTTS2/{Name}", name, name);
            }
        }
    }

    private async Task<ITtsSynthesiser?> CreateModuleSynthesiser(string engine, string voiceDir, string dataDir, ILogger voiceLogger)
    {
        string modulePath = Path.Combine(Paths.VoiceModules, engine);
        try
        {
            await new VoiceModuleSetupService(engine, logger).Install();
        }
        catch (Exception ex)
        {
            logger.LogError("Failed to download/install voice module '{Engine}': {Error}", engine, ex.Message);
            return null;
        }

        if (!Directory.Exists(modulePath))
        {
            logger.LogWarning("Voice module '{Engine}' not found at {Path} — skipping.", engine, modulePath);
            return null;
        }

        if (!Directory.Exists(voiceDir))
        {
            logger.LogWarning("Voice directory {Path} does not exist — skipping.", voiceDir);
            return null;
        }

        int port = modulePorts.GetValueOrDefault(engine, FIRST_VOICE_MODULE_PORT + modulePorts.Count);

        List<string> extraArgs = new();
        if (!string.IsNullOrEmpty(dataDir))
            extraArgs.Add($"--data-dir \"{dataDir}\"");
        if (PhonemeSubstitutions.Path is { } substitutionsPath)
            extraArgs.Add($"--phoneme-subs \"{substitutionsPath}\"");
        extraArgs.Add("--cpu");

        return new VoiceModuleSynthesiser(modulePath, voiceDir, port, voiceLogger,
            extraArgs: string.Join(" ", extraArgs), idleStopMinutes: config.Modules.Voice.IdleStopMinutes);
    }

    private static void PlayAudio(byte[] wav, string python, ILogger logger)
    {
        _ = Task.Run(async () =>
        {
            await playLock.WaitAsync();
            string wavFile = Path.Combine(Path.GetTempPath(), $"ari_speech_{Guid.NewGuid():N}.wav");
            string scriptPath = Path.Combine(Path.GetTempPath(), $"ari_play_{Guid.NewGuid():N}.py");
            try
            {
                File.WriteAllBytes(wavFile, wav);
                File.WriteAllText(scriptPath,
                    "import sounddevice as sd, soundfile as sf\n" +
                    $"data, sr = sf.read(r'{wavFile}')\n" +
                    "sd.play(data, sr, blocking=True)\n" +
                    $"import os; os.remove(r'{wavFile}')\n");

                Process? player = Process.Start(new ProcessStartInfo
                {
                    FileName = python,
                    Arguments = $"\"{scriptPath}\"",
                    UseShellExecute = false,
                    RedirectStandardError = true,
                });
                if (player == null)
                {
                    logger.LogError("[Voice] Failed to start audio playback");
                    return;
                }

                string stderr = await player.StandardError.ReadToEndAsync();
                await player.WaitForExitAsync();
                if (player.ExitCode != 0)
                    logger.LogError("[Voice] Playback failed: {Error}", stderr);
            }
            finally
            {
                try { File.Delete(scriptPath); } catch { }
                playLock.Release();
            }
        });
    }

    /// ##########################


    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (startupFailed)
            return;


        logger.LogInformation("ARI is shutting down...");

        if (llmModule is not null)
            await llmModule.Channels.Notify(new Notice { Kind = NoticeKind.Offline });

        // Plugins first, while everything they use is still up.
        await CompiledPlugins.StopAllAsync(TimeSpan.FromSeconds(PLUGIN_STOP_SECONDS));

        // Each step on its own: one that throws must not skip the rest, or llama-server and the voice engines are
        // left running after ARI has gone.
        void Step(string what, Action action)
        {
            try { action(); }
            catch (Exception ex) { logger.LogWarning(ex, "Shutdown: {What} failed; carrying on.", what); }
        }
        Step("speech queue", () => speechQueue?.Dispose());
        Step("voice engine", () => synthesiser?.Dispose());
        Step("calendar", () => calendarModule?.Dispose());
        Step("LLM servers", () =>
        {
            llmModule?.StopAllServersAsync();
            llmModule?.Dispose();
        });
        Step("image generation", () => imageGenModule?.Shutdown());

        if (apiModule is not null)
            await apiModule.Stop(cancellationToken);

        await base.StopAsync(cancellationToken);
    }
}

internal sealed class PluginHost(ILoggerFactory loggers, Func<LLMModule?> llm, Func<CancellationToken> stopping, Action<Task> track) : IPluginHost
{
    public ILoggerFactory Loggers => loggers;
    public LLMModule? Llm => llm();
    public CancellationToken Stopping => stopping();
    public string PluginsFolder => ScriptPlugins.Folder;
    public void Track(Task task) => track(task);

    public Task Receive(Message message, Handling handling) => llm()?.Channels.Receive(message, handling) ?? Task.CompletedTask;
    public Task<string?> Command(string text, bool isOwner) => llm()?.Channels.Command(text, isOwner) ?? Task.FromResult<string?>(null);
    public void LinkOwner(string service, string id) => llm()?.Channels.LinkOwner(service, id);
}
