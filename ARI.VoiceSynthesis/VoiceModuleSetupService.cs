using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.VoiceSynthesis;

// A missing module is downloaded from the release named in voice-modules.json before its setup.py runs.
public class VoiceModuleSetupService(string moduleName, ILogger? logger = null)
{
    public string ModuleDir => Path.Combine(Paths.VoiceModules, moduleName);

    private static readonly HttpClient http = new();

    public async Task Install()
    {
        if (!Directory.Exists(ModuleDir))
            await DownloadFromGitHub();

        string setupScript = Path.Combine(ModuleDir, "setup.py");
        if (!File.Exists(setupScript))
        {
            logger?.LogWarning("[{Module}] No setup.py found at {Path} — skipping install.", moduleName, setupScript);
            return;
        }

        logger?.LogInformation("[{Module}] Running setup.py install...", moduleName);
        await RunSetup(setupScript);
        logger?.LogInformation("[{Module}] Setup complete.", moduleName);
    }

    private async Task DownloadFromGitHub()
    {
        string? repo = LookupRepo();
        if (repo is null)
        {
            logger?.LogWarning("[{Module}] No GitHub repo mapping found — cannot auto-download.", moduleName);
            return;
        }

        logger?.LogInformation("[{Module}] Module not installed. Downloading latest release from {Repo}...", moduleName, repo);

        string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
        if (http.DefaultRequestHeaders.UserAgent.Count == 0)
            http.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("ARI", "1.0"));
        string json = await http.GetStringAsync(apiUrl);
        JsonDocument release = JsonDocument.Parse(json);
        string tag = release.RootElement.GetProperty("tag_name").GetString()!;
        string tarball = $"https://github.com/{repo}/archive/refs/tags/{tag}.tar.gz";

        logger?.LogInformation("[{Module}] Downloading {Tag}...", moduleName, tag);

        string tempTar = Path.Combine(Path.GetTempPath(), $"ari-module-{moduleName}-{Guid.NewGuid():N}.tar.gz");
        try
        {
            await using (Stream stream = await http.GetStreamAsync(tarball))
            await using (FileStream file = File.Create(tempTar))
                await stream.CopyToAsync(file);

            Directory.CreateDirectory(Path.GetDirectoryName(ModuleDir)!);

            string tempExtract = Path.Combine(Path.GetTempPath(), $"ari-module-{moduleName}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempExtract);

            Process tar = Process.Start(new ProcessStartInfo
            {
                FileName = "tar",
                Arguments = $"-xzf \"{tempTar}\" -C \"{tempExtract}\"",
                UseShellExecute = false,
                RedirectStandardError = true,
            })!;
            await tar.WaitForExitAsync();

            string[] extracted = Directory.GetDirectories(tempExtract);
            if (extracted.Length != 1)
                throw new Exception($"Expected one directory in archive, got {extracted.Length}");

            Directory.Move(extracted[0], ModuleDir);

            Directory.Delete(tempExtract, true);
            logger?.LogInformation("[{Module}] Installed {Tag} to {Path}.", moduleName, tag, ModuleDir);

            // Some assets, such as base model weights, aren't in the source archive.
            if (release.RootElement.TryGetProperty("assets", out JsonElement assets))
            {
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    string name = asset.GetProperty("name").GetString()!;
                    string downloadUrl = asset.GetProperty("browser_download_url").GetString()!;
                    string destPath = Path.Combine(ModuleDir, "Models", "LibriTTS", name);

                    if (File.Exists(destPath))
                        continue;

                    logger?.LogInformation("[{Module}] Downloading asset {Name}...", moduleName, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    await using Stream assetStream = await http.GetStreamAsync(downloadUrl);
                    await using FileStream destFile = File.Create(destPath);
                    await assetStream.CopyToAsync(destFile);
                    logger?.LogInformation("[{Module}] Saved {Name} ({Size}).", moduleName, name, new FileInfo(destPath).Length);
                }
            }
        }
        finally
        {
            if (File.Exists(tempTar))
                File.Delete(tempTar);
        }
    }

    private string? LookupRepo()
    {
        string registryPath = Path.Combine(Paths.BuildPath, "voice-modules.json");
        if (!File.Exists(registryPath))
        {
            registryPath = Path.Combine(AppContext.BaseDirectory, "voice-modules.json");
            if (!File.Exists(registryPath))
                return null;
        }

        Dictionary<string, string>? registry = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(registryPath));
        return registry?.GetValueOrDefault(moduleName);
    }

    private async Task RunSetup(string setupScript)
    {
        // setup.py builds the venv from the interpreter running it, so it gets the version the module asks for.
        string python = await VoiceModulePython.For(ModuleDir);
        logger?.LogInformation("[{Module}] Using Python {Version}.", moduleName, VoiceModulePython.VersionFor(ModuleDir));
        ProcessStartInfo info = new()
        {
            FileName               = python,
            Arguments              = $"\"{setupScript}\" install --module-dir \"{ModuleDir}\"",
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            WorkingDirectory       = ModuleDir,
        };

        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException($"Failed to start setup for {moduleName}");

        StringBuilder captured = new();

        Task stdoutTask = StreamLines(process.StandardOutput, line =>
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            captured.AppendLine(line);
            logger?.LogDebug("[{Module}] {Line}", moduleName, line);
        });

        Task stderrTask = StreamLines(process.StandardError, line =>
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            captured.AppendLine(line);
            if (line.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase))
                logger?.LogDebug("[{Module}] {Line}", moduleName, line);
            else
                logger?.LogWarning("[{Module}] {Line}", moduleName, line);
        });

        await Task.WhenAll(stdoutTask, stderrTask);
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
            throw new SetupException(
                $"{moduleName} setup failed (exit {process.ExitCode})",
                SetupDiagnostics.Diagnose(captured.ToString()));
    }

    public string? FindVenvPython()
    {
        string venvPy = Path.Combine(ModuleDir, "venv",
            OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python3");
        return File.Exists(venvPy) ? venvPy : null;
    }

    private static async Task StreamLines(StreamReader reader, Action<string> onLine)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
            onLine(line);
    }
}
