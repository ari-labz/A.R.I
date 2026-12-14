using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;

namespace ARI.Common;

public static class Shared
{
    private static ILoggerFactory loggerFactory = NullLoggerFactory.Instance;

    public static ILogger Logger { get; private set; } = NullLogger.Instance;

    public static string LogPath { get; set; } = "";

    // Dreams, reminders and the master user's own Discord DMs belong to this account; null until the user store has loaded.
    public static string? MasterUserId { get; set; }

    // With DevMode on Engram never runs, so automated launches (which set ARI_DEVMODE=1) can never change the brain.
    public static bool DevMode { get; private set; }

    // Only flips the flag; LLMModule.SetDevMode is what swaps the brain.
    public static void SetDevMode(bool on) => DevMode = on;

    public static void ResolveDevMode(bool configValue)
    {
        string environmentValue = (Environment.GetEnvironmentVariable("ARI_DEVMODE") ?? "").Trim().ToLowerInvariant();
        bool environmentForcesOn = environmentValue is "1" or "true" or "yes" or "on";
        // The environment can only turn DevMode on, never off.
        DevMode = environmentForcesOn || configValue;
    }

    // The bare name finds it on PATH; a managed download replaces it with a full path.
    public static string LlamaServer { get; set; } = "llama-server";

    public static string? EspeakNgPath { get; set; }

    public static LlamaCppStatus LlamaCpp { get; set; } = new();

    // Set by ARI.Core and called by ARI.API, which can't reference each other.
    public static Func<Task<string?>>? LlamaCppUpdate { get; set; }
    public static Action<string>? LlamaCppSetPath { get; set; }
    public static Action? LlamaCppSuppressUpdates { get; set; }
    public static Action? LlamaCppEnableUpdates { get; set; }

    public static void InitialiseLogger(ILoggerFactory factory, string categoryName = "ARI")
    {
        loggerFactory = factory;
        Logger = factory.CreateLogger(categoryName);
    }

    public static ILogger GetLogger(string categoryName) => loggerFactory.CreateLogger(categoryName);

    public static Process RunCommand(string command, string arguments)
    {
        ProcessStartInfo processInfo = new ProcessStartInfo(command, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        Process process = Process.Start(processInfo)
            ?? throw new Exception($"Failed to start process: {command} {arguments}");

        return process;
    }
}

public class LlamaCppStatus
{
    public string? InstallPath { get; set; }
    public string? InstalledVersion { get; set; }
    public string? LatestVersion { get; set; }
    public bool ManagedByAri { get; set; }
    public bool UpdateAvailable { get; set; }
    public bool SuppressUpdatePrompt { get; set; }
}
