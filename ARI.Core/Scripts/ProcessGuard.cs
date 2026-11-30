using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ARI.Core.Scripts;

// A stale instance, such as one left running from a terminal, keeps ARI's ports and makes a fresh launch fail to bind.
// Matching is on the executable, never the whole command line, and the launcher's own ancestors are never touched.
public static class ProcessGuard
{
    private const int LOGGED_COMMAND_LENGTH = 120;
    private const int EXIT_WAIT_MS = 3000;

    public static void KillStaleInstances(ILogger logger)
    {
        try
        {
            List<(int Pid, int Ppid, string Command)> processes = ListProcesses();
            HashSet<int> protectedPids = AncestorsOf(Environment.ProcessId, processes);

            List<Process> victims = new();
            foreach ((int pid, int _, string command) in processes)
            {
                if (protectedPids.Contains(pid) || !IsAriProcess(command))
                    continue;

                string shownCommand = command.Length > LOGGED_COMMAND_LENGTH ? $"{command[..LOGGED_COMMAND_LENGTH]}…" : command;
                logger.LogWarning("[ProcessGuard] Killing stale ARI process {Pid}: {Cmd}", pid, shownCommand);
                try
                {
                    Process victim = Process.GetProcessById(pid);
                    victim.Kill(entireProcessTree: true);
                    victims.Add(victim);
                }
                catch { }
            }

            // Their ports must be free before this instance binds, or it still hits "address already in use".
            foreach (Process victim in victims)
            {
                try { victim.WaitForExit(EXIT_WAIT_MS); } catch { }
                victim.Dispose();
            }

            logger.LogInformation("[ProcessGuard] {Killed} stale ARI process(es) cleared.", victims.Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning("[ProcessGuard] Scan failed ({Error}) — continuing startup.", ex.Message);
        }
    }

    // An editor or shell that merely mentions "ARI.Core" in its arguments must never match, so only the executable counts.
    private static bool IsAriProcess(string command)
    {
        string executable = ExecutableOf(command);
        string executableName = executable.Contains('/') ? executable[(executable.LastIndexOf('/') + 1)..] : executable;

        if (executableName == "ARI.Core")
            return true;
        if (executableName == "dotnet" && command.Contains("ARI.Core.dll", StringComparison.Ordinal))
            return true;
        if (executableName.StartsWith("Python", StringComparison.OrdinalIgnoreCase) || executableName is "python" or "python3")
            return command.Contains("whisper_serve.py", StringComparison.Ordinal)
                || command.Contains("StyleTTS2/serve.py", StringComparison.Ordinal);
        // Only ARI's own llama-server, never a generic one.
        if (executableName == "llama-server")
            return command.Contains("/A.R.I/", StringComparison.Ordinal);
        return false;
    }

    private static string ExecutableOf(string command)
    {
        int space = command.IndexOf(' ');
        return space < 0 ? command : command[..space];
    }

    private static HashSet<int> AncestorsOf(int start, List<(int Pid, int Ppid, string Command)> processes)
    {
        Dictionary<int, int> parentOf = processes.ToDictionary(process => process.Pid, process => process.Ppid);
        HashSet<int> chain = new() { start };
        int current = start;
        while (parentOf.TryGetValue(current, out int parent) && parent > 0 && chain.Add(parent))
            current = parent;
        return chain;
    }

    private static List<(int Pid, int Ppid, string Command)> ListProcesses()
    {
        ProcessStartInfo startInfo = new() { FileName = "ps", RedirectStandardOutput = true, UseShellExecute = false };
        startInfo.ArgumentList.Add("-axo");
        startInfo.ArgumentList.Add("pid=,ppid=,command=");
        using Process ps = Process.Start(startInfo)!;
        string output = ps.StandardOutput.ReadToEnd();
        ps.WaitForExit();

        List<(int, int, string)> processes = new();
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimStart();
            int firstSpace = line.IndexOf(' ');
            if (firstSpace <= 0 || !int.TryParse(line[..firstSpace], out int pid))
                continue;

            string rest = line[(firstSpace + 1)..].TrimStart();
            int secondSpace = rest.IndexOf(' ');
            if (secondSpace <= 0 || !int.TryParse(rest[..secondSpace], out int ppid))
                continue;

            string command = rest[(secondSpace + 1)..].TrimStart();
            if (command.Length > 0)
                processes.Add((pid, ppid, command));
        }
        return processes;
    }
}
