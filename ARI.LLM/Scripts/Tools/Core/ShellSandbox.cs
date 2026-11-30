using System.Diagnostics;
using System.Text.Json;
using ARI.Common;

namespace ARI.LLM;

/// <summary>Fences in commands nobody looked at. A shell or run_code call that runs without the owner approving that exact run
/// (auto-approve, an allow-listed command, a read-only one) goes through macOS sandbox-exec: it may write only in its working folder,
/// this conversation's scratchpad, temp folders and the usual tool caches, so a bad script, skill or confused model can't change files
/// elsewhere in the home folder. A run the owner approved when asked goes outside the fence, as before.
/// Settings in sandbox_settings.json: enabled (default true), network (default true; false blocks everything but localhost).
/// macOS only for now; elsewhere commands run as they did.</summary>
internal static class ShellSandbox
{
    private const string SANDBOX_EXEC = "/usr/bin/sandbox-exec";
    private static string SettingsFile => Path.Combine(Paths.PersistentData, "sandbox_settings.json");

    private static (bool Enabled, bool Network) Settings()
    {
        try
        {
            if (!File.Exists(SettingsFile))
                return (true, true);
            using JsonDocument d = JsonDocument.Parse(File.ReadAllText(SettingsFile));
            bool on  = !d.RootElement.TryGetProperty("enabled", out JsonElement e) || e.ValueKind != JsonValueKind.False;
            bool net = !d.RootElement.TryGetProperty("network", out JsonElement n) || n.ValueKind != JsonValueKind.False;
            return (on, net);
        }
        catch { return (true, true); }
    }

    internal static bool Available => OperatingSystem.IsMacOS() && File.Exists(SANDBOX_EXEC) && Settings().Enabled;

    /// <summary>Folders a fenced command may write to, besides its own working folder.</summary>
    private static IEnumerable<string> Writable(string cwd, Thread? thread)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return cwd;
        if (thread?.FilesystemRoot is { } root) yield return root;
        yield return Paths.ServerDir("Scratchpad");
        yield return Path.GetTempPath();
        yield return "/private/tmp";
        yield return "/private/var/folders";
        yield return "/dev";
        // Package managers and build tools write caches here; refusing them breaks ordinary builds.
        foreach (string rel in new[] { "Library/Caches", ".cache", ".npm", ".nuget", ".dotnet", ".cargo", ".rustup", ".gradle", ".m2", ".local/share/pnpm", ".bun", "go/pkg" })
            yield return Path.Combine(home, rel);
    }

    private static string Quote(string path) => "\"" + Resolve(path).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    // sandbox-exec matches real paths, so /tmp and /var must be written as /private/…
    private static string Resolve(string path)
    {
        try { string full = Path.GetFullPath(path); return new DirectoryInfo(full).ResolveLinkTarget(true)?.FullName ?? full; }
        catch { return path; }
    }

    internal static string Profile(string cwd, Thread? thread, bool network)
    {
        string writes = string.Join(" ", Writable(cwd, thread).Distinct().Select(p => $"(subpath {Quote(p)})"));
        return "(version 1)\n(allow default)\n(deny file-write*)\n" +
               $"(allow file-write* {writes})\n" +
               (network ? "" : "(deny network*)\n(allow network* (remote ip \"localhost:*\"))\n");
    }

    /// <summary>Wraps a prepared process start so it runs fenced in. Returns it unchanged when the sandbox is off or not available.</summary>
    internal static ProcessStartInfo Wrap(ProcessStartInfo psi, Thread? thread)
    {
        if (!Available)
            return psi;
        (_, bool network) = Settings();
        string inner = psi.FileName;
        List<string> args = psi.ArgumentList.ToList();
        psi.FileName = SANDBOX_EXEC;
        psi.ArgumentList.Clear();
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(Profile(psi.WorkingDirectory, thread, network));
        psi.ArgumentList.Add(inner);
        foreach (string a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>Appended to a fenced command's output when it was refused a write, so Ari knows why and asks rather than working around it.</summary>
    internal const string REFUSED_NOTE = "\n[System: this command ran in the sandbox, which only lets it write in this conversation's folder, its scratchpad and temp folders. " +
                                        "If it needs to write somewhere else, tell the owner and ask; approving the command when asked runs it outside the sandbox.]";
}
