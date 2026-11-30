using System.Runtime.InteropServices;
using System.Text.Json;

namespace ARI.Common;

// Summary is the first line of every log, so a pasted log says where it came from.
public static class BuildInfo
{
    // Required by ADDITIONAL-TERMS.md (Term 3): forks must keep this credit and may add their own after it.
    public const string CREDIT = "A·R·I was created by Xywren — the original project: https://github.com/ari-labz/A.R.I";
    private const string UNKNOWN_VERSION = "0.0.0";

    public static string Version { get; } = ReadVersion();

    // Set by the official .NET container images that ARI's Docker image is built on.
    public static bool InDocker { get; } = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";

    public static string Summary =>
        $"A·R·I {Version} — {(InDocker ? "Docker" : "native")} ({RuntimeInformation.RuntimeIdentifier}, {OsName()}), .NET {Environment.Version}";

    private static string ReadVersion()
    {
        try
        {
            string manifestFile = Path.Combine(AppContext.BaseDirectory, "manifest.json");
            if (File.Exists(manifestFile))
            {
                using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestFile));
                if (manifest.RootElement.TryGetProperty("version", out JsonElement versionElement) && versionElement.GetString() is { Length: > 0 } version)
                    return version;
            }
        }
        catch { }
        return UNKNOWN_VERSION;
    }

    // On Linux the kernel string says little ("6.8.0-45-generic"); the distro's own name is more use.
    private static string OsName()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                foreach (string line in File.ReadLines("/etc/os-release"))
                {
                    if (line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))
                        return line["PRETTY_NAME=".Length..].Trim('"');
                }
            }
            catch { }
        }

        if (OperatingSystem.IsMacOS())
            return $"macOS {Environment.OSVersion.Version}";
        return RuntimeInformation.OSDescription.Trim();
    }
}
