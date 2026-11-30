using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace ARI.Common;

// ARI downloads its own Pythons: a clean Mac only has Apple's install-dialog stub and Windows only the Store alias.
// Builds are python-build-standalone (relocatable CPython, the same builds uv uses), kept in tools/python/<major.minor>.
public static class PythonRuntime
{
    private const string RELEASES_API = "https://api.github.com/repos/astral-sh/python-build-standalone/releases/latest";
    private const int PYTHON_MAJOR = 3;
    private const int DOWNLOAD_TIMEOUT_MINUTES = 30;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> installLocks = new();
    private static readonly HttpClient http = CreateClient();

    private static string Root => Path.Combine(Paths.Tools, "python");
    private static string DefaultMarker => Path.Combine(Root, "default.txt");

    // Some recent Python, never a promised one: only for code that runs on any Python 3. ARI_PYTHON overrides it.
    // Once downloaded the same one is kept, so venvs built from it stay valid.
    public static async Task<string> Default(CancellationToken ct = default)
    {
        string? fromEnvironment = Environment.GetEnvironmentVariable("ARI_PYTHON");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
            return fromEnvironment;

        if (File.Exists(DefaultMarker) && Installed(File.ReadAllText(DefaultMarker).Trim()) is { } kept)
            return kept;

        SemaphoreSlim installLock = installLocks.GetOrAdd("default", _ => new SemaphoreSlim(1, 1));
        await installLock.WaitAsync(ct);
        try
        {
            // Another caller may have installed it while this one waited.
            if (File.Exists(DefaultMarker) && Installed(File.ReadAllText(DefaultMarker).Trim()) is { } raced)
                return raced;

            (string minor, string url) = PickAsset(await LatestAssets(ct), wantMinor: null);
            string executable = await Install(minor, url, ct);
            Directory.CreateDirectory(Root);
            await File.WriteAllTextAsync(DefaultMarker, minor, ct);
            return executable;
        }
        finally { installLock.Release(); }
    }

    // For modules and plugins that need a particular version: they build their own venv from the path this returns.
    public static async Task<string> Ensure(string minorVersion, CancellationToken ct = default)
    {
        string minor = NormaliseMinor(minorVersion);
        if (Installed(minor) is { } executable)
            return executable;

        SemaphoreSlim installLock = installLocks.GetOrAdd(minor, _ => new SemaphoreSlim(1, 1));
        await installLock.WaitAsync(ct);
        try
        {
            if (Installed(minor) is { } raced)
                return raced;

            (_, string url) = PickAsset(await LatestAssets(ct), wantMinor: minor);
            return await Install(minor, url, ct);
        }
        finally { installLock.Release(); }
    }

    // The pyenv/uv .python-version convention, which voice modules use to declare theirs.
    public static string DeclaredVersion(string dir, string fallback)
    {
        string versionFile = Path.Combine(dir, ".python-version");
        string? line = File.Exists(versionFile)
            ? File.ReadLines(versionFile).Select(text => text.Trim()).FirstOrDefault(text => text.Length > 0 && !text.StartsWith('#'))
            : null;
        return line is not null && Regex.IsMatch(line, @"^\d+\.\d+") ? NormaliseMinor(line) : fallback;
    }

    public static string VenvPython(string venvDir) =>
        Path.Combine(venvDir, OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python");

    // A venv left behind by a Python that no longer runs (Apple's stub, a removed Homebrew) is rebuilt.
    public static async Task<string> EnsureVenv(string venvDir, string python, CancellationToken ct = default)
    {
        string venvPython = VenvPython(venvDir);
        if (File.Exists(venvPython) && await Runs(venvPython, ct))
            return venvPython;
        if (Directory.Exists(venvDir))
            Directory.Delete(venvDir, recursive: true);

        Directory.CreateDirectory(Path.GetDirectoryName(venvDir)!);
        (int code, string output) = await RunCaptured(python, ["-m", "venv", venvDir], ct);
        if (code != 0 || !File.Exists(venvPython))
            throw new InvalidOperationException($"Couldn't create a Python venv at {venvDir}: {output.Trim()}");
        return venvPython;
    }


    /// ##########################
    ///     Install
    /// ##########################
    private static string? Installed(string minor)
    {
        if (minor.Length == 0)
            return null;

        string executable = ExecutableIn(Path.Combine(Root, minor));
        return File.Exists(executable) ? executable : null;
    }

    private static string ExecutableIn(string dir) =>
        Path.Combine(dir, OperatingSystem.IsWindows() ? "python.exe" : "bin/python3");

    private static async Task<string> Install(string minor, string url, CancellationToken ct)
    {
        string target = Path.Combine(Root, minor);
        string staging = Path.Combine(Root, $".staging-{minor}-{Guid.NewGuid():N}");
        string archive = $"{staging}.tar.gz";
        Directory.CreateDirectory(staging);
        Shared.Logger.LogInformation("Downloading Python {Version} for ARI: {Url}", minor, url);
        try
        {
            await using (Stream download = await http.GetStreamAsync(url, ct))
            await using (FileStream archiveFile = File.Create(archive))
                await download.CopyToAsync(archiveFile, ct);

            (int code, string output) = await RunCaptured("tar", ["-xzf", archive, "-C", staging], ct);
            if (code != 0)
                throw new InvalidOperationException($"Couldn't unpack Python {minor}: {output.Trim()}");

            // The archive holds a single python/ folder, which becomes tools/python/<minor>.
            string unpacked = Path.Combine(staging, "python");
            if (!File.Exists(ExecutableIn(unpacked)))
                throw new InvalidOperationException($"The Python {minor} download has no interpreter in it.");
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            Directory.Move(unpacked, target);
        }
        finally
        {
            try { File.Delete(archive); } catch { }
            try { Directory.Delete(staging, recursive: true); } catch { }
        }

        string executable = ExecutableIn(target);
        if (!await Runs(executable, ct))
            throw new InvalidOperationException($"Python {minor} was downloaded but doesn't run on this machine.");
        Shared.Logger.LogInformation("Python {Version} ready: {Path}", minor, executable);
        return executable;
    }
    /// ##########################


    /// ##########################
    ///     Picking a build
    /// ##########################
    private static async Task<List<(string Name, string Url)>> LatestAssets(CancellationToken ct)
    {
        using JsonDocument release = JsonDocument.Parse(await http.GetStringAsync(RELEASES_API, ct));
        return release.RootElement.GetProperty("assets").EnumerateArray()
            .Select(asset => (asset.GetProperty("name").GetString() ?? "", asset.GetProperty("browser_download_url").GetString() ?? ""))
            .ToList();
    }

    // Free-threaded and pre-release builds are never picked.
    internal static (string Minor, string Url) PickAsset(IEnumerable<(string Name, string Url)> assets, string? wantMinor)
    {
        string triple = PlatformTriple();
        Regex pattern = new($@"^cpython-(\d+)\.(\d+)\.(\d+)\+\d+-{Regex.Escape(triple)}-install_only\.tar\.gz$");

        List<(string Url, int Major, int Minor, int Patch)> builds = assets
            .Select(asset => (asset.Url, Match: pattern.Match(asset.Name)))
            .Where(candidate => candidate.Match.Success)
            .Select(candidate => (candidate.Url,
                Major: int.Parse(candidate.Match.Groups[1].Value),
                Minor: int.Parse(candidate.Match.Groups[2].Value),
                Patch: int.Parse(candidate.Match.Groups[3].Value)))
            .Where(build => build.Major == PYTHON_MAJOR)
            .ToList();

        if (wantMinor is not null)
        {
            builds = builds.Where(build => $"{build.Major}.{build.Minor}" == wantMinor).ToList();
        }
        else
        {
            // One version behind the newest: a brand-new Python often has no prebuilt wheels yet for packages like matplotlib.
            List<int> minors = builds.Select(build => build.Minor).Distinct().OrderByDescending(minor => minor).ToList();
            if (minors.Count > 1)
                builds = builds.Where(build => build.Minor == minors[1]).ToList();
        }

        (string Url, int Major, int Minor, int Patch) best = builds.OrderByDescending(build => build.Minor).ThenByDescending(build => build.Patch).FirstOrDefault();
        if (best.Url is null)
            throw new InvalidOperationException(wantMinor is null
                ? $"No Python build is published for this machine ({triple})."
                : $"No Python {wantMinor} build is published for this machine ({triple}).");
        return ($"{best.Major}.{best.Minor}", best.Url);
    }

    internal static string PlatformTriple()
    {
        string arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "aarch64",
            Architecture.X64   => "x86_64",
            Architecture other => throw new PlatformNotSupportedException($"ARI can't fetch Python for {other} processors."),
        };

        if (OperatingSystem.IsMacOS())
            return $"{arch}-apple-darwin";
        if (OperatingSystem.IsWindows())
            return $"{arch}-pc-windows-msvc";
        return $"{arch}-unknown-linux-gnu";
    }

    internal static string NormaliseMinor(string version)
    {
        Match match = Regex.Match(version.Trim(), @"^(\d+)\.(\d+)");
        if (!match.Success)
            throw new ArgumentException($"\"{version}\" isn't a Python version like 3.11.", nameof(version));
        return $"{match.Groups[1].Value}.{match.Groups[2].Value}";
    }
    /// ##########################


    /// ##########################
    ///     Processes
    /// ##########################
    private static async Task<bool> Runs(string executable, CancellationToken ct)
    {
        try { return (await RunCaptured(executable, ["-c", "import sys; sys.exit(0)"], ct)).Code == 0; }
        catch { return false; }
    }

    private static async Task<(int Code, string Output)> RunCaptured(string executable, string[] arguments, CancellationToken ct)
    {
        ProcessStartInfo startInfo = new(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Couldn't start {executable}.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await stdout + await stderr);
    }

    private static HttpClient CreateClient()
    {
        HttpClient client = new() { Timeout = TimeSpan.FromMinutes(DOWNLOAD_TIMEOUT_MINUTES) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ARI-Server/1.0");
        return client;
    }
    /// ##########################
}
