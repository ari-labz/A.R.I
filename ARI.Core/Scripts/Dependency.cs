using System.Text.RegularExpressions;
using ARI.Common;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ARI.Core.Scripts;

public class Dependency
{
    private const int HEALTH_CHECK_TIMEOUT_SEC = 10;
    private const int DOWNLOAD_TIMEOUT_SEC = 60;
    private const string ESPEAK_MARKER_VERSION = "1.52.0";

    private static readonly string[] brewPaths = ["/opt/homebrew/bin", "/usr/local/bin"];
    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static string ConfigPath => Path.Combine(Paths.PersistentData, "llamacpp.json");


    /// ##########################
    ///     espeak-ng
    /// ##########################

    public static async Task CheckEspeakNg()
    {
        string installDir = Paths.EspeakNg;
        string markerPath = Path.Combine(installDir, ".installed");

        if (File.Exists(markerPath))
        {
            Shared.Logger.LogInformation("espeak-ng already provisioned.");
            Shared.EspeakNgPath = installDir;
            return;
        }

        string? existing = await FindExistingEspeakNg();
        if (existing is not null)
        {
            Shared.Logger.LogInformation("Found system espeak-ng: {Path}", existing);
            Shared.EspeakNgPath = Path.GetDirectoryName(Path.GetDirectoryName(existing))!;
            return;
        }

        Shared.Logger.LogInformation("espeak-ng not found. Installing...");

        try
        {
            if (OperatingSystem.IsMacOS())
                await InstallEspeakNgMac(installDir);
            else if (OperatingSystem.IsLinux())
                await InstallEspeakNgLinux(installDir);
            else if (OperatingSystem.IsWindows())
                await InstallEspeakNgWindows(installDir);

            File.WriteAllText(markerPath, ESPEAK_MARKER_VERSION);
            Shared.EspeakNgPath = installDir;
            Shared.Logger.LogInformation("espeak-ng ready: {Path}", installDir);
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning(
                "Failed to install espeak-ng: {Error}. StyleTTS2 voice will not work. " +
                "See https://github.com/espeak-ng/espeak-ng for manual install instructions.", ex.Message);
        }
    }

    private static async Task<string?> FindExistingEspeakNg()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "eSpeak NG", "libespeak-ng.dll")]
            : OperatingSystem.IsMacOS()
                ? ["/opt/homebrew/lib/libespeak-ng.dylib", "/usr/local/lib/libespeak-ng.dylib"]
                : ["/usr/lib/x86_64-linux-gnu/libespeak-ng.so.1", "/usr/lib/aarch64-linux-gnu/libespeak-ng.so.1",
                   "/usr/lib/libespeak-ng.so.1"];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        string? onPath = await ResolveCommandPath("espeak-ng");
        if (onPath is not null)
        {
            string dir = Path.GetDirectoryName(onPath)!;
            string libDir = Path.Combine(Path.GetDirectoryName(dir)!, "lib");
            string extension = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so.1";
            string library = Path.Combine(libDir, $"libespeak-ng{extension}");
            if (File.Exists(library))
                return library;
        }

        return null;
    }

    private static async Task InstallEspeakNgMac(string installDir)
    {
        Directory.CreateDirectory(installDir);
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(DOWNLOAD_TIMEOUT_SEC) };

        string tokenJson = await http.GetStringAsync(
            "https://ghcr.io/token?scope=repository:homebrew/core/espeak-ng:pull");
        string token = JsonDocument.Parse(tokenJson).RootElement.GetProperty("token").GetString()!;

        string archPrefix = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64_" : "";

        string infoJson = await http.GetStringAsync("https://formulae.brew.sh/api/formula/espeak-ng.json");
        using JsonDocument info = JsonDocument.Parse(infoJson);
        string sha = "";
        foreach (JsonProperty file in info.RootElement.GetProperty("bottle")
                     .GetProperty("stable").GetProperty("files").EnumerateObject())
        {
            if (file.Name.StartsWith(archPrefix) && !file.Name.Contains("linux"))
            {
                sha = file.Value.GetProperty("sha256").GetString() ?? "";
                break;
            }
        }

        if (string.IsNullOrEmpty(sha))
            throw new Exception("Could not determine espeak-ng bottle hash from Homebrew API.");

        string blobUrl = $"https://ghcr.io/v2/homebrew/core/espeak-ng/blobs/sha256:{sha}";

        using HttpRequestMessage request = new(HttpMethod.Get, blobUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();

        string tarPath = Path.Combine(installDir, "espeak-ng.tar.gz");
        await using (FileStream tarFile = File.Create(tarPath))
            await response.Content.CopyToAsync(tarFile);

        Process tar = Process.Start(new ProcessStartInfo("tar",
            $"xzf \"{tarPath}\" -C \"{installDir}\" --strip-components=2")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
        })!;
        await tar.WaitForExitAsync();
        File.Delete(tarPath);
    }

    private static async Task InstallEspeakNgLinux(string installDir)
    {
        string? apt = await ResolveCommandPath("apt-get");
        if (apt is not null)
        {
            Process install = Process.Start(new ProcessStartInfo("sudo", "apt-get install -y espeak-ng")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            await install.WaitForExitAsync();
            if (install.ExitCode == 0)
                return;
        }

        string? dnf = await ResolveCommandPath("dnf");
        if (dnf is not null)
        {
            Process install = Process.Start(new ProcessStartInfo("sudo", "dnf install -y espeak-ng")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            await install.WaitForExitAsync();
            if (install.ExitCode == 0)
                return;
        }

        throw new Exception(
            "Could not install espeak-ng. Please install it manually: " +
            "Debian/Ubuntu: 'sudo apt install espeak-ng', Fedora: 'sudo dnf install espeak-ng'");
    }

    private static async Task InstallEspeakNgWindows(string installDir)
    {
        Directory.CreateDirectory(installDir);
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(DOWNLOAD_TIMEOUT_SEC) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ARI-Server/1.0");

        string json = await http.GetStringAsync(
            "https://api.github.com/repos/espeak-ng/espeak-ng/releases/latest");
        using JsonDocument release = JsonDocument.Parse(json);

        string? msiUrl = null;
        foreach (JsonElement asset in release.RootElement.GetProperty("assets").EnumerateArray())
        {
            string name = asset.GetProperty("name").GetString() ?? "";
            if (name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            {
                msiUrl = asset.GetProperty("browser_download_url").GetString();
                break;
            }
        }

        if (msiUrl is null)
            throw new Exception("No MSI found in espeak-ng GitHub releases.");

        string msiPath = Path.Combine(installDir, "espeak-ng.msi");
        Shared.Logger.LogInformation("Downloading espeak-ng MSI...");
        await using (Stream download = await http.GetStreamAsync(msiUrl))
        await using (FileStream msiFile = File.Create(msiPath))
            await download.CopyToAsync(msiFile);

        Process msiexec = Process.Start(new ProcessStartInfo("msiexec",
            $"/i \"{msiPath}\" /qn INSTALLDIR=\"{installDir}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        await msiexec.WaitForExitAsync();
        File.Delete(msiPath);

        if (msiexec.ExitCode != 0)
            throw new Exception($"espeak-ng MSI install failed (exit {msiexec.ExitCode}).");
    }
    /// ##########################


    /// ##########################
    ///     llama.cpp
    /// ##########################
    // Tries the saved path, then an existing install, and only then downloads a prebuilt release.
    public static async Task CheckLlamaCpp()
    {
        EnsureBrewInPath();
        LlamaCppStatus config = LoadConfig();

        if (!string.IsNullOrEmpty(config.InstallPath))
        {
            string? saved = FindLlamaServerIn(config.InstallPath);
            if (saved is not null)
            {
                Shared.LlamaServer = saved;
                Shared.LlamaCpp = config;
                Shared.Logger.LogInformation("Using configured llama-server: {Path}", saved);
                _ = CheckForUpdate(config);
                return;
            }
            Shared.Logger.LogWarning("Saved llama.cpp path no longer valid: {Path}", config.InstallPath);
        }

        string? existing = await DetectExisting();
        if (existing is not null)
        {
            string dir = ResolveInstallDir(existing);
            Shared.LlamaServer = existing;
            config.InstallPath = dir;
            config.InstalledVersion = await GetVersion(existing);
            config.ManagedByAri = false;
            SaveConfig(config);
            Shared.LlamaCpp = config;
            Shared.Logger.LogInformation("Found existing llama-server: {Path} (v{Version})", existing, config.InstalledVersion ?? "unknown");
            _ = CheckForUpdate(config);
            return;
        }

        Shared.Logger.LogInformation("llama-server not found. Downloading...");
        string installDir = config.InstallPath is { Length: > 0 } ? config.InstallPath : DefaultInstallPath();
        string server = await DownloadPrebuilt(installDir);
        Shared.LlamaServer = server;
        config.InstallPath = installDir;
        config.InstalledVersion = await GetVersion(server);
        config.ManagedByAri = true;
        SaveConfig(config);
        Shared.LlamaCpp = config;
    }

    public static async Task<string?> UpdateLlamaCpp()
    {
        LlamaCppStatus config = LoadConfig();
        string installDir = config.InstallPath is { Length: > 0 } ? config.InstallPath : DefaultInstallPath();

        Shared.Logger.LogInformation("Updating llama.cpp...");
        string server = await DownloadPrebuilt(installDir);
        Shared.LlamaServer = server;
        config.InstallPath = installDir;
        config.InstalledVersion = await GetVersion(server);
        config.LatestVersion = config.InstalledVersion;
        config.ManagedByAri = true;
        config.UpdateAvailable = false;
        SaveConfig(config);
        Shared.LlamaCpp = config;
        Shared.Logger.LogInformation("llama.cpp updated to {Version}", config.InstalledVersion);
        return config.InstalledVersion;
    }

    public static void SetLlamaCppPath(string path)
    {
        LlamaCppStatus config = LoadConfig();
        config.InstallPath = path;
        SaveConfig(config);
        Shared.LlamaCpp = config;
    }

    public static void SuppressLlamaCppUpdates()
    {
        LlamaCppStatus config = LoadConfig();
        config.SuppressUpdatePrompt = true;
        SaveConfig(config);
        Shared.LlamaCpp = config;
    }

    public static void EnableLlamaCppUpdates()
    {
        LlamaCppStatus config = LoadConfig();
        config.SuppressUpdatePrompt = false;
        SaveConfig(config);
        Shared.LlamaCpp = config;
    }

    // Somewhere other tools also look, so they can share ARI's copy.
    public static string DefaultInstallPath()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "llama.cpp");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "llama.cpp");
    }

    /// ##########################


    /// ##########################
    ///     Detection
    /// ##########################
    private static async Task<string?> DetectExisting()
    {
        // Checked first because an app launched from Finder doesn't have Homebrew on its PATH.
        string? brew = FindInBrewBins("llama-server");
        if (brew is not null)
            return brew;

        string? onPath = await ResolveCommandPath("llama-server");
        if (onPath is not null)
            return onPath;

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] common = OperatingSystem.IsWindows()
            ? [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "llama.cpp"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "llama.cpp"),
              ]
            : [
                Path.Combine(home, "llama.cpp"),
                "/usr/local/bin",
                "/opt/llama.cpp",
              ];

        foreach (string dir in common)
        {
            string? found = FindLlamaServerIn(dir);
            if (found is not null)
                return found;
        }

        // Where older versions of ARI kept their own copy.
        return FindLlamaServerIn(Paths.ServerDir(Path.Combine("tools", "llama.cpp")));
    }

    private static string? FindInBrewBins(string name)
    {
        foreach (string dir in brewPaths)
        {
            string candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static string? FindLlamaServerIn(string dir)
    {
        if (!Directory.Exists(dir))
            return null;

        string name = OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";
        return Directory.EnumerateFiles(dir, name, SearchOption.AllDirectories).FirstOrDefault();
    }

    private static string ResolveInstallDir(string serverPath)
    {
        string dir = Path.GetDirectoryName(serverPath)!;
        if (Path.GetFileName(dir).Equals("bin", StringComparison.OrdinalIgnoreCase))
            dir = Path.GetDirectoryName(dir)!;
        return dir;
    }

    /// ##########################


    /// ##########################
    ///     Version
    /// ##########################
    private static async Task<string?> GetVersion(string serverPath)
    {
        try
        {
            Process server = Process.Start(new ProcessStartInfo(serverPath, "--version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            string output = (await server.StandardOutput.ReadToEndAsync()).Trim();
            await server.WaitForExitAsync();
            return output.Length > 0 ? output.Split('\n')[0].Trim() : null;
        }
        catch { return null; }
    }

    private static async Task CheckForUpdate(LlamaCppStatus config)
    {
        if (config.SuppressUpdatePrompt)
            return;

        try
        {
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(HEALTH_CHECK_TIMEOUT_SEC) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ARI-Server/1.0");
            JsonElement release = await FetchLatestRelease(http);
            string latestTag = release.GetProperty("tag_name").GetString() ?? "";

            config.LatestVersion = latestTag;
            config.UpdateAvailable = !string.IsNullOrEmpty(config.InstalledVersion)
                && BuildNumber(latestTag) > BuildNumber(config.InstalledVersion);
            SaveConfig(config);
            Shared.LlamaCpp = config;

            if (config.UpdateAvailable)
                Shared.Logger.LogInformation("llama.cpp update available: {Latest} (installed: {Current})", latestTag, config.InstalledVersion);
        }
        catch (Exception ex)
        {
            Shared.Logger.LogDebug("Failed to check for llama.cpp updates: {Error}", ex.Message);
        }
    }

    /// ##########################


    /// ##########################
    ///     Download
    /// ##########################
    private static async Task<string> DownloadPrebuilt(string installDir)
    {
        Directory.CreateDirectory(installDir);

        using HttpClient http = new();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ARI-Server/1.0");

        Shared.Logger.LogInformation("Fetching latest llama.cpp release...");
        JsonElement release = await FetchLatestRelease(http);

        (string? url, bool isTarGz) = SelectAsset(release.GetProperty("assets"));
        if (url is null)
            throw new Exception(
                "No prebuilt llama.cpp binary matched this platform. " +
                "Please install llama.cpp manually and ensure 'llama-server' is on your PATH.");

        string archivePath = Path.Combine(installDir, isTarGz ? "llama.tar.gz" : "llama.zip");
        Shared.Logger.LogInformation("Downloading llama.cpp: {Url}", url);
        await using (Stream download = await http.GetStreamAsync(url))
        await using (FileStream archiveFile = File.Create(archivePath))
            await download.CopyToAsync(archiveFile);

        Shared.Logger.LogInformation("Extracting llama.cpp to {Dir}...", installDir);

        if (isTarGz)
        {
            Process tar = Process.Start(new ProcessStartInfo("tar", $"xzf \"{archivePath}\" -C \"{installDir}\" --strip-components=1")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
            })!;
            await tar.WaitForExitAsync();
        }
        else
        {
            ZipFile.ExtractToDirectory(archivePath, installDir, overwriteFiles: true);
            // A zip that unpacks into one llama-* folder is flattened, as tar's --strip-components does for the tarball.
            string[] nested = Directory.GetDirectories(installDir, "llama-*");
            if (nested.Length == 1)
            {
                foreach (string file in Directory.GetFiles(nested[0], "*", SearchOption.AllDirectories))
                {
                    string relativePath = Path.GetRelativePath(nested[0], file);
                    string destination = Path.Combine(installDir, relativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Move(file, destination, overwrite: true);
                }
                Directory.Delete(nested[0], recursive: true);
            }
        }

        File.Delete(archivePath);

        string exe = FindLlamaServerIn(installDir)
            ?? throw new Exception("llama-server not found inside the downloaded llama.cpp archive.");

        if (!OperatingSystem.IsWindows())
        {
            foreach (string bin in Directory.EnumerateFiles(Path.GetDirectoryName(exe)!, "llama-*"))
            {
                Process chmod = Process.Start(new ProcessStartInfo("chmod", $"+x \"{bin}\"") { UseShellExecute = false })!;
                await chmod.WaitForExitAsync();
            }
        }

        Shared.Logger.LogInformation("llama-server ready: {Path}", exe);
        return exe;
    }

    // Not releases/latest: upstream also tags asset-less milestone releases that GitHub marks as latest.
    private static async Task<JsonElement> FetchLatestRelease(HttpClient http)
    {
        string json = await http.GetStringAsync("https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=30");
        using JsonDocument releases = JsonDocument.Parse(json);

        foreach (JsonElement release in releases.RootElement.EnumerateArray())
        {
            JsonElement assets = release.GetProperty("assets");
            if (assets.GetArrayLength() > 0 && SelectAsset(assets).Url is not null)
                return release.Clone();
        }

        throw new Exception("No llama.cpp release with a binary for this platform was found.");
    }

    // Version strings vary ("b11565", "version: 10305 (31558dbb7)"), but the build number is always there.
    private static int BuildNumber(string version)
    {
        Match match = Regex.Match(version, @"\d{4,6}");
        return match.Success ? int.Parse(match.Value) : 0;
    }

    private static (string? Url, bool IsTarGz) SelectAsset(JsonElement assets)
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "macos" : "ubuntu";
        string arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

        List<(string Name, string Url)> candidates = new();
        foreach (JsonElement asset in assets.EnumerateArray())
        {
            string name = (asset.GetProperty("name").GetString() ?? "").ToLowerInvariant();
            string url = asset.GetProperty("browser_download_url").GetString() ?? "";
            if ((name.EndsWith(".zip") || name.EndsWith(".tar.gz"))
                && name.Contains($"-{os}-") && name.Contains(arch)
                && !name.Contains("xcframework") && !name.Contains("cudart"))
                candidates.Add((name, url));
        }

        if (OperatingSystem.IsMacOS())
        {
            (string Name, string Url) match = candidates.FirstOrDefault();
            return match.Url is not null ? (match.Url, match.Name.EndsWith(".tar.gz")) : (null, false);
        }

        // Vulkan, because it runs on both Nvidia and AMD.
        (string Name, string Url) vulkan = candidates.FirstOrDefault(candidate => candidate.Name.Contains("vulkan"));
        if (vulkan.Url is not null)
            return (vulkan.Url, vulkan.Name.EndsWith(".tar.gz"));

        return (null, false);
    }

    /// ##########################


    /// ##########################
    ///     Saved state
    /// ##########################
    private static LlamaCppStatus LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
                return JsonSerializer.Deserialize<LlamaCppStatus>(File.ReadAllText(ConfigPath), jsonOptions) ?? new();
        }
        catch { }
        return new();
    }

    private static void SaveConfig(LlamaCppStatus config)
    {
        try { File.WriteAllText(ConfigPath, JsonSerializer.Serialize(config, jsonOptions)); }
        catch (Exception ex) { Shared.Logger.LogWarning("Failed to save llama.cpp config: {Error}", ex.Message); }
    }

    /// ##########################


    /// ##########################
    ///     Utilities
    /// ##########################
    private static void EnsureBrewInPath()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        string current = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in brewPaths)
        {
            if (!current.Split(':').Contains(dir))
                current = $"{dir}:{current}";
        }
        Environment.SetEnvironmentVariable("PATH", current);
    }

    private static async Task<string?> ResolveCommandPath(string command)
    {
        try
        {
            string finder = OperatingSystem.IsWindows() ? "where" : "which";
            Process lookup = Process.Start(new ProcessStartInfo(finder, command)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            string output = (await lookup.StandardOutput.ReadToEndAsync()).Trim();
            await lookup.WaitForExitAsync();
            if (lookup.ExitCode == 0 && output.Length > 0)
                return output.Split('\n')[0].Trim();
            return null;
        }
        catch { return null; }
    }
    /// ##########################
}
