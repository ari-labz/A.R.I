using System.Diagnostics;
using System.Text.Json;
using ARI.Common;

namespace ARI.LLM;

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

    private static IEnumerable<string> Writable(string cwd, Thread? thread)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return cwd;
        if (thread?.FilesystemRoot is { } root)
            yield return root;
        yield return Paths.ServerDir("Scratchpad");
        yield return Path.GetTempPath();
        yield return "/private/tmp";
        yield return "/private/var/folders";
        yield return "/dev";
        // Package managers and build tools write caches here.
        foreach (string rel in new[] { "Library/Caches", ".cache", ".npm", ".nuget", ".dotnet", ".templateengine", ".cargo", ".rustup", ".gradle", ".m2", ".local/share/pnpm", ".bun", "go/pkg", ".local", ".pyenv", ".nvm", ".volta", ".deno", "Library/Python", "Library/pnpm" })
            yield return Path.Combine(home, rel);
        // Homebrew installs land here, so a build can fetch a missing tool itself.
        if (Directory.Exists("/opt/homebrew"))
            yield return "/opt/homebrew";
    }

    private static string Quote(string path) => "\"" + Resolve(path).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    // sandbox-exec matches real paths, so /tmp and /var are written resolved.
    private static string Resolve(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            return new DirectoryInfo(full).ResolveLinkTarget(true)?.FullName ?? full;
        }
        catch { return path; }
    }

    internal static string Profile(string cwd, Thread? thread, bool network)
    {
        string writes = string.Join(" ", Writable(cwd, thread).Distinct().Select(p => $"(subpath {Quote(p)})"));
        return "(version 1)\n(allow default)\n(deny file-write*)\n" +
               $"(allow file-write* {writes})\n" +
               $"(deny file-read* {SecretRules()})\n" +
               (network ? "" : "(deny network*)\n(allow network* (remote ip \"localhost:*\"))\n");
    }

    // A sandboxed command can still read anything, so a page or message that talks her into running one could
    // otherwise print ARI's own keys and passwords. Nothing she builds needs these; an approved command runs unsandboxed.
    internal static string SecretRules()
    {
        string server = Path.Combine(Paths.AppData, "Server");
        string Esc(string p) => System.Text.RegularExpressions.Regex.Escape(Resolve(p));
        return string.Join(" ",
            $"(subpath {Quote(Paths.Keys)})",
            $"(literal {Quote(Paths.Secrets)})",
            $"(literal {Quote(Path.Combine(server, "Discord.json"))})",
            $"(literal {Quote(Path.Combine(server, "GitHub.json"))})",
            $"(regex #\"^{Esc(Paths.UsersDb).Replace("\"", "\\\"")}\")");
    }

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
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        return psi;
    }

    // So she knows why a write failed.
    internal const string REFUSED_NOTE = "\n[System: this command ran in the sandbox, which only lets it write in this conversation's folder, its scratchpad and temp folders. " +
                                        "If it needs to write somewhere else, tell the owner and ask; approving the command when asked runs it outside the sandbox.]";
}
