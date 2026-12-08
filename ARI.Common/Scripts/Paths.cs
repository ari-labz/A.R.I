namespace ARI.Common;

// Every on-disk location ARI uses comes from here, so moving one (another data drive, a shared model library) is one edit.
// AppData survives updates (override APP_DATA_ROOT); BuildPath holds only build output (APP_INSTALL_ROOT); Models is split out
// so ARI can share a model library other tools already use (MODELS_PATH).
public static class Paths
{
    public static string AppData { get; }
    public static string BuildPath { get; }
    public static string Models { get; }

    public static string PersistentData { get; }
    public static string Voices { get; }
    public static string Brain { get; }
    public static string Logs { get; }
    public static string ChatLogs { get; }
    // One file per run, never overwritten, so a crash from an earlier run stays readable after a restart.
    public static string SystemLogs { get; }
    public static string DTILogs { get; }
    public static string DreamLogs { get; }
    public static string ChatHistory { get; }
    // Conversations held in DevMode are logged apart, so test chats never mix with real ones (or reach a replay of them).
    // Reading tools keep using the real folders: a dev run still sees the owner's real history.
    public static string ChatHistoryDev { get; }
    public static string ChatLogsDev { get; }
    public static string ChatHistoryForWriting => Shared.DevMode ? ChatHistoryDev : ChatHistory;
    public static string ChatLogsForWriting => Shared.DevMode ? ChatLogsDev : ChatLogs;
    public static string PersistedThreads => Shared.DevMode ? PersistedThreadsDev : PersistedThreadsLive;
    // Emptied at every start, so a test run survives a reboot but never mixes with the real conversations.
    public static string PersistedThreadsDev { get; }
    private static string PersistedThreadsLive { get; }
    public static string Feedback { get; }
    public static string Keys { get; }
    public static string Push { get; }
    public static string LLMConfigs { get; }
    public static string UsersDb { get; }
    public static string HiddenThreads { get; }

    public static string VoiceModules { get; }

    // Mutable state lives apart from StyleTts2Source and ListenerScript, which are install content.
    public static string StyleTts2Data { get; }

    public static string ListenerData { get; }

    // Kept at a short path: deep package paths such as torch's license files would pass Windows' 260-character limit.
    public static string VoiceSynthesisVenv { get; }
    public static string VoiceSynthesisPython { get; }
    public static string ListenerVenv { get; }
    public static string ListenerPython { get; }

    public static string Tools { get; }
    public static string EspeakNg { get; }

    // Never in BuildPath, which an update may replace wholesale.
    public static string AriConfig { get; }
    public static string Secrets { get; }

    public static string ClientData { get; }

    // Install content: read-only, never written at runtime.
    public static string AppDataDefaults { get; }
    public static string WwwRoot { get; }
    public static string StyleTts2Source { get; }
    public static string ListenerScript { get; }
    public static string ListenerRequirements { get; }

    static Paths()
    {
        string? dataOverride = Environment.GetEnvironmentVariable("APP_DATA_ROOT");
        if (dataOverride is not null)
            AppData = dataOverride;
        else if (OperatingSystem.IsWindows())
            AppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ARI");
        else
            AppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ARI");

        string? installOverride = Environment.GetEnvironmentVariable("APP_INSTALL_ROOT");
        if (installOverride is not null)
        {
            BuildPath = installOverride;
        }
        else if (TryFindDevBuildRoot() is { } devBuild)
        {
            // A source checkout builds into the repo's devbuild/ so the OS install folder stays reserved for real installs.
            BuildPath = devBuild;
        }
        else if (OperatingSystem.IsWindows())
        {
            BuildPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "A.R.I");
        }
        else if (OperatingSystem.IsMacOS())
        {
            BuildPath = "/Applications/A.R.I";
        }
        else
        {
            BuildPath = "/opt/A.R.I";
        }

        string? modelsOverride = Environment.GetEnvironmentVariable("MODELS_PATH");
        if (!string.IsNullOrEmpty(modelsOverride))
            Models = modelsOverride;
        else
            Models = Path.Combine(AppData, "Models");

        PersistentData = Path.Combine(AppData, "Server");
        Directory.CreateDirectory(PersistentData);
        Voices         = ServerDir("Voices");
        Brain          = ServerDir("Brain");
        Logs           = ServerDir("Logs");
        ChatLogs       = ServerDir("Logs/ChatLogs");
        SystemLogs     = ServerDir("Logs/SystemLogs");
        DTILogs        = ServerDir("Logs/DTILogs");
        DreamLogs      = ServerDir("Logs/DreamLogs");
        ChatHistory    = ServerDir("ChatHistory");
        ChatHistoryDev = ServerDir("ChatHistory.devrun");
        ChatLogsDev    = ServerDir("Logs/ChatLogs.devrun");
        PersistedThreadsLive = Path.Combine(AppData, "Server", "PersistedThreads");
        PersistedThreadsDev  = Path.Combine(AppData, "Server", "PersistedThreads.devrun");
        Feedback       = ServerDir("Feedback");
        Keys           = ServerDir("Keys");
        Push           = ServerDir("Push");
        LLMConfigs     = ServerDir("LLMConfigs");
        UsersDb        = Path.Combine(PersistentData, "users.db");
        HiddenThreads  = ServerDir("HiddenThreads");
        VoiceModules   = ServerDir("VoiceModules");
        StyleTts2Data  = ServerDir("External/StyleTTS2");
        ListenerData   = ServerDir("External/Listener");

        VoiceSynthesisVenv   = Path.Combine(AppData, "venvs", "voicesynth");
        VoiceSynthesisPython = Path.Combine(VoiceSynthesisVenv, OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python");
        ListenerVenv         = Path.Combine(AppData, "venvs", "listener");
        ListenerPython       = Path.Combine(ListenerVenv, OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python");

        Tools    = Path.Combine(AppData, "tools");
        EspeakNg = Path.Combine(Tools, "espeak-ng");

        AriConfig = Path.Combine(AppData, "Server", "AriConfig.json");
        Secrets   = Path.Combine(AppData, "Server", "secrets.env");

        ClientData = Path.Combine(AppData, "Client");
        Directory.CreateDirectory(ClientData);

        AppDataDefaults = Path.Combine(BuildPath, "AppDataDefaults");
        WwwRoot         = Path.Combine(BuildPath, "wwwroot");
        StyleTts2Source = Path.Combine(BuildPath, "External", "StyleTTS2");
        ListenerScript       = Path.Combine(BuildPath, "Listener", "whisper_serve.py");
        ListenerRequirements = Path.Combine(BuildPath, "Listener", "requirements.txt");
    }

    // An installed build has no ARI.sln above it, so this finds nothing there.
    private static string? TryFindDevBuildRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (dir.GetFiles("ARI.sln").Length > 0)
                return Path.Combine(dir.FullName, "devbuild");
            dir = dir.Parent;
        }
        return null;
    }

    // Thread keys may contain characters a path can't, such as ':'.
    public static string ScratchpadDir(string threadKey)
    {
        string safeKey = string.Concat(threadKey.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return ServerDir($"Scratchpad/{safeKey}");
    }

    public static string ServerDir(string sub)
    {
        string path = Path.Combine(AppData, "Server", sub);
        Directory.CreateDirectory(path);
        return path;
    }

    public static string ClientDir(string sub)
    {
        string path = Path.Combine(ClientData, sub);
        Directory.CreateDirectory(path);
        return path;
    }

    public static string ResolveOverride(string path)
    {
        if (string.IsNullOrEmpty(path))
            return "";

        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(BuildPath, path));
    }
}
