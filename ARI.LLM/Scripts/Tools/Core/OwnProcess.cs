using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ARI.LLM;

// A command Ari runs gets a session and process group of its own. Started the plain way it shares the group of ARI.Core, the
// Console, llama-server and the voice engine, so a signal sent to the command's group takes all of them down too.
internal static class OwnProcess
{
    private const int SIGKILL = 9;
    private const string PERL = "/usr/bin/perl";
    private static readonly string? setsid = new[] { "/usr/bin/setsid", "/bin/setsid" }.FirstOrDefault(File.Exists);

    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int signal);
    [DllImport("libc", SetLastError = true)] private static extern int getpgid(int pid);

    internal static Process Start(ProcessStartInfo psi)
    {
        // A missing program still has to fail here, so the caller can say it isn't installed.
        if (!OperatingSystem.IsWindows() && OnPath(psi))
            Isolate(psi);
        return Process.Start(psi)!;
    }

    private static void Isolate(ProcessStartInfo psi)
    {
        List<string> command = [psi.FileName, .. psi.ArgumentList];
        // macOS has no setsid command. Both ways replace themselves with the command, so the process id stays the same.
        if (setsid is not null)
            psi.FileName = setsid;
        else if (File.Exists(PERL))
        {
            psi.FileName = PERL;
            command.InsertRange(0, ["-MPOSIX", "-e", "POSIX::setsid(); exec { $ARGV[0] } @ARGV or exit 127;", "--"]);
        }
        else
            return;
        psi.ArgumentList.Clear();
        foreach (string part in command)
            psi.ArgumentList.Add(part);
    }

    private static bool OnPath(ProcessStartInfo psi)
    {
        if (psi.FileName.Contains('/'))
            return File.Exists(psi.FileName);
        string path = psi.Environment.TryGetValue("PATH", out string? p) && p is not null ? p : "";
        return path.Split(':', StringSplitOptions.RemoveEmptyEntries).Any(dir => File.Exists(Path.Combine(dir, psi.FileName)));
    }

    /// <summary>Stops the command and everything it started, and nothing else.</summary>
    internal static void Stop(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                return;
            }
            if (process.HasExited)
                return;
            // Only a group the command leads is its own; otherwise it would be ARI's.
            if (getpgid(process.Id) == process.Id)
                kill(-process.Id, SIGKILL);
            else
                process.Kill(entireProcessTree: true);
        }
        catch { /* already gone */ }
    }
}
