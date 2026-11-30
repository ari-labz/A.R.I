using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace ARI.Common;

// Kept in ARI's own tools folder, pinned and checksum-verified, so nothing is installed system-wide or by hand.
public static class GhCli
{
    public const string VERSION = "2.101.0";

    private static readonly SemaphoreSlim installLock = new(1, 1);

    private static string VersionDir => Path.Combine(Paths.ServerDir("tools/gh"), VERSION);

    // Inside ARI's folder so gh never reads or writes the user's own ~/.config/gh.
    public static string ConfigDir => Paths.ServerDir("tools/gh/config");

    public static string? ExecutablePath
    {
        get
        {
            if (!Directory.Exists(VersionDir))
                return null;

            string exe = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
            return Directory.EnumerateFiles(VersionDir, exe, SearchOption.AllDirectories).FirstOrDefault();
        }
    }

    public static async Task<string?> EnsureInstalledAsync()
    {
        if (ExecutablePath is { } existing)
            return existing;

        await installLock.WaitAsync();
        try
        {
            // Another caller may have installed it while this one waited.
            if (ExecutablePath is { } raced)
                return raced;

            (string asset, bool isZip) = AssetName();
            string baseUrl = $"https://github.com/cli/cli/releases/download/v{VERSION}";
            using HttpClient http = new();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ARI-Server/1.0");

            Shared.Logger.LogInformation("Downloading gh {Version}: {Asset}", VERSION, asset);
            byte[] archive = await http.GetByteArrayAsync($"{baseUrl}/{asset}");
            string checksums = await http.GetStringAsync($"{baseUrl}/gh_{VERSION}_checksums.txt");
            string expected = checksums.Split('\n')
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(parts => parts.Length == 2 && parts[1] == asset)?[0]
                ?? throw new Exception($"No checksum listed for {asset}.");
            string actual = Convert.ToHexStringLower(SHA256.HashData(archive));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"Checksum mismatch for {asset} — refusing to install it.");

            Directory.CreateDirectory(VersionDir);
            string archivePath = Path.Combine(VersionDir, asset);
            await File.WriteAllBytesAsync(archivePath, archive);
            if (isZip)
            {
                ZipFile.ExtractToDirectory(archivePath, VersionDir, overwriteFiles: true);
            }
            else
            {
                using Process tar = Process.Start(new ProcessStartInfo("tar", ["xzf", archivePath, "-C", VersionDir]) { UseShellExecute = false })!;
                await tar.WaitForExitAsync();
            }
            File.Delete(archivePath);

            string exe = ExecutablePath ?? throw new Exception("gh executable not found in the downloaded archive.");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(exe, File.GetUnixFileMode(exe) | UnixFileMode.UserExecute);
            Shared.Logger.LogInformation("gh ready: {Path}", exe);
            return exe;
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("Could not install gh: {Err}", ex.Message);
            return null;
        }
        finally { installLock.Release(); }
    }

    private static (string Asset, bool IsZip) AssetName()
    {
        string arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
        if (OperatingSystem.IsMacOS())
            return ($"gh_{VERSION}_macOS_{arch}.zip", true);
        if (OperatingSystem.IsWindows())
            return ($"gh_{VERSION}_windows_{arch}.zip", true);
        return ($"gh_{VERSION}_linux_{arch}.tar.gz", false);
    }
}
