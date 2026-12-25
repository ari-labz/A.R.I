using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.Listener;

// Independent of the voice venv, so neither can break the other.
public class ListenerSetupService(ILogger? logger = null)
{
    private const string VENV_SUBDIR = "venv";
    // faster-whisper's ctranslate2 and onnxruntime publish wheels for this version; the newest Python often lags behind.
    private const string PYTHON_VERSION = "3.11";

    // Over 500 MB, so only installed when the careful model is switched on.
    private const string CAREFUL_PACKAGE = "mlx-audio==0.6.5";

    public async Task<string> Install(bool carefulModel = false)
    {
        string venv = Paths.ListenerVenv;
        Directory.CreateDirectory(Paths.ListenerData);
        Directory.CreateDirectory(Path.GetDirectoryName(venv)!);

        string venvPy = Path.Combine(venv, OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python");

        logger?.LogInformation("Preparing the Listener virtual environment (Python {Version})...", PYTHON_VERSION);
        await PythonRuntime.EnsureVenv(venv, await PythonRuntime.Ensure(PYTHON_VERSION));

        string pip = Path.Combine(venv, OperatingSystem.IsWindows() ? @"Scripts\pip.exe" : "bin/pip");
        logger?.LogInformation("Installing Listener dependencies...");
        await RunExe(venvPy, "-m pip install -q --upgrade pip", Paths.ListenerData);

        if (File.Exists(Paths.ListenerRequirements))
            await RunExe(pip, $"install -q -r \"{Paths.ListenerRequirements}\"", Paths.ListenerData);
        else
            await RunExe(pip, "install -q faster-whisper websockets numpy", Paths.ListenerData);

        if (carefulModel && OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64)
            await RunExe(pip, $"install -q {CAREFUL_PACKAGE}", Paths.ListenerData);

        logger?.LogInformation("Listener environment ready.");
        return venvPy;
    }

    private async Task RunExe(string exe, string args, string workDir)
    {
        ProcessStartInfo info = new()
        {
            FileName               = exe,
            Arguments              = args,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            WorkingDirectory       = workDir,
        };

        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException($"Failed to start: {exe}");

        StringBuilder captured = new();

        Task stdoutTask = StreamLines(process.StandardOutput, line =>
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            captured.AppendLine(line);
            logger?.LogDebug("[setup] {Line}", line);
        });

        Task stderrTask = StreamLines(process.StandardError, line =>
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            captured.AppendLine(line);
            if (line.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase))
                logger?.LogDebug("[setup] {Line}", line);
            else
                logger?.LogWarning("[setup] {Line}", line);
        });

        await Task.WhenAll(stdoutTask, stderrTask);
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
            throw new SetupException($"Setup step failed (exit {process.ExitCode}): {exe} {args}", SetupDiagnostics.Diagnose(captured.ToString()));
    }

    private static async Task StreamLines(StreamReader reader, Action<string> onLine)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
            onLine(line);
    }
}
