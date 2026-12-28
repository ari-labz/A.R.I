using ARI.API;
using ARI.Common;
using ARI.LLM;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace ARI.Core;

// Updates an installed ARI with nobody at the machine: it unpacks the new version beside the running one, switches only after ten
// quiet minutes, and the relaunch script puts the old version back if the new one doesn't answer. See Documentation/Installer/Auto-Update.md.
internal static class AutoUpdate
{
    // The Console closes itself on this code so the relaunched app can open.
    public const int EXIT_CODE = 75;
    // Old versions are kept for a quick manual rollback.
    private const int KEEP_VERSIONS = 3;
    private const int RELAUNCH_START_WAIT_MS = 5000;
    private const int PARENT_LOOKUP_WAIT_MS = 2000;
    private const int DOWNLOAD_TIMEOUT_MINUTES = 30;

    private static readonly TimeSpan firstCheckAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan checkEvery = TimeSpan.FromHours(1);
    private static readonly TimeSpan idleFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan quietPoll = TimeSpan.FromSeconds(5);
    private static bool waitingForQuiet;

    private static readonly HttpClient http = CreateClient();

    public static void Start(Func<LLMModule?> llm, IHostApplicationLifetime lifetime, int apiPort, ILogger log, CancellationToken stop)
    {
        AutoUpdateStore.State state = AutoUpdateStore.Get();
        if (state.PendingFrom is { } from)
        {
            bool updated = from != BuildInfo.Version;
            string result = updated ? $"Updated {from} → {BuildInfo.Version}" : $"Update from {from} didn't take; still on {from}";
            log.LogInformation("[AutoUpdate] {Result}.", result);
            AutoUpdateStore.Update(saved =>
            {
                saved.PendingFrom = null;
                saved.LastResult = result;
                saved.LastAt = DateTime.UtcNow;
            });
            if (updated)
                RemoveOldVersions(log);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await AutoUpdateStore.WaitForNextCheck(firstCheckAfter, stop);
                while (!stop.IsCancellationRequested)
                {
                    AutoUpdateStore.Busy = true;
                    waitingForQuiet = false;
                    try
                    {
                        if (await TryUpdate(llm, lifetime, apiPort, log, stop))
                            return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogWarning("[AutoUpdate] {Err}", ex.Message);
                        Remember($"Update failed: {ex.Message}");
                    }
                    finally { AutoUpdateStore.Busy = false; }
                    // "Check now" in the control panel cuts this wait short. With an update ready it goes straight back to watching:
                    // it used to look away for an hour each time, and missed the quiet it was waiting for.
                    await AutoUpdateStore.WaitForNextCheck(waitingForQuiet ? quietPoll : checkEvery, stop);
                }
            }
            catch (OperationCanceledException) { }
        }, stop);
    }

    // Null when running from source rather than an install.
    private static string? ServerDir()
    {
        string? installRoot = Environment.GetEnvironmentVariable("APP_INSTALL_ROOT");
        return installRoot is null ? null : Directory.GetParent(Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar))?.FullName;
    }

    private static async Task<bool> TryUpdate(Func<LLMModule?> llm, IHostApplicationLifetime lifetime, int apiPort, ILogger log, CancellationToken stop)
    {
        if (!AutoUpdateStore.Get().Enabled || Shared.DevMode)
            return false;
        if (ServerDir() is not { } serverDir)
            return false;

        await UpdateCheck.EnsureCheckedAsync(force: true);
        if (!UpdateCheck.Outdated || UpdateCheck.LatestVersion is not { } version)
            return false;

        string asset = $"ARI_Server_v{version}_{Platform()}.zip";
        string url = UpdateCheck.AssetUrl(asset) ?? throw new InvalidOperationException($"{version} is out but has no {asset} to download.");

        // The maintainer signs a release by hand after GitHub has built it, so it can be out for a while without a signature.
        if (UpdateCheck.AssetUrl(ReleaseCheck.SUMS) is not { } sumsUrl || UpdateCheck.AssetUrl(ReleaseCheck.SIGNATURE) is not { } signatureUrl)
        {
            Record(log, $"{version} is out but isn't signed yet; it installs once it is");
            return false;
        }
        string hash = ReleaseCheck.SignedHash(await http.GetByteArrayAsync(sumsUrl, stop), await http.GetByteArrayAsync(signatureUrl, stop), asset, ReleaseCheck.TrustedKeys());

        await Unpack(serverDir, version, url, hash, log, stop);

        if (!await WaitForQuiet(llm, stop))
        {
            waitingForQuiet = true;
            Record(log, $"{version} is ready; waiting for a quiet moment to switch over");
            return false;
        }

        string current = BuildInfo.Version;
        string pidsArg = string.Join(" ", new[] { Environment.ProcessId }.Concat(ParentProcessId() is int consolePid ? [consolePid] : Array.Empty<int>()));
        await File.WriteAllTextAsync(Path.Combine(serverDir, "current.txt"), version, stop);
        StartRelaunch(serverDir, current, version, apiPort, pidsArg);

        log.LogInformation("[AutoUpdate] Quiet and {Version} is ready: switching over and restarting.", version);
        AutoUpdateStore.Update(saved =>
        {
            saved.PendingFrom = current;
            saved.LastResult = $"Restarting {current} → {version}";
            saved.LastAt = DateTime.UtcNow;
        });
        Environment.ExitCode = EXIT_CODE;
        lifetime.StopApplication();
        return true;
    }

    // Unpacks into a staging folder first, so a half-finished download is never mistaken for an install.
    private static async Task<string> Unpack(string serverDir, string version, string url, string hash, ILogger log, CancellationToken stop)
    {
        string target = Path.Combine(serverDir, version);
        if (File.Exists(Path.Combine(target, OperatingSystem.IsWindows() ? "ARI.Core.exe" : "ARI.Core")))
            return target;

        string staging = Path.Combine(serverDir, $".update-{version}");
        string zip = $"{staging}.zip";
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);

        log.LogInformation("[AutoUpdate] Downloading {Version}: {Url}", version, url);
        try
        {
            await using (Stream download = await http.GetStreamAsync(url, stop))
            await using (FileStream zipFile = File.Create(zip))
                await download.CopyToAsync(zipFile, stop);
            await ReleaseCheck.CheckFile(zip, hash, stop);

            if (OperatingSystem.IsWindows())
            {
                ZipFile.ExtractToDirectory(zip, staging, overwriteFiles: true);
            }
            else
            {
                // unzip keeps the symlinks inside the Mac app bundle; .NET's extractor doesn't.
                (int code, string output) = await Run("unzip", ["-oq", zip, "-d", staging], stop);
                if (code != 0)
                    throw new InvalidOperationException($"Couldn't unpack {version}: {output.Trim()}");

                string consoleDir = Path.Combine(staging, "Console");
                foreach (string file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                {
                    bool isServer = Path.GetFileName(file) == "ARI.Core";
                    bool isConsole = Path.GetExtension(file).Length == 0 && Path.GetDirectoryName(file) == consoleDir;
                    if (isServer || isConsole)
                        File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
            }
            if (!File.Exists(Path.Combine(staging, OperatingSystem.IsWindows() ? "ARI.Core.exe" : "ARI.Core")))
                throw new InvalidOperationException($"The {version} download has no server in it.");

            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
            log.LogInformation("[AutoUpdate] {Version} unpacked to {Dir}.", version, target);
            return target;
        }
        finally
        {
            try { File.Delete(zip); } catch { }
            try
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
            catch { }
        }
    }

    // Dreams don't count as busy; brain saves still waiting do.
    private static async Task<bool> WaitForQuiet(Func<LLMModule?> llm, CancellationToken stop)
    {
        DateTime start = DateTime.UtcNow;
        DateTime lastBusy = DateTime.UtcNow;
        while (DateTime.UtcNow - start < checkEvery)
        {
            if (llm() is { } module && (!module.IsIdle || !module.MemoryQueueEmpty))
                lastBusy = DateTime.UtcNow;
            else if (DateTime.UtcNow - lastBusy >= idleFor)
                return true;
            await Task.Delay(quietPoll, stop);
        }
        return false;
    }


    /// ##########################
    ///     Relaunch
    /// ##########################
    private static void StartRelaunch(string serverDir, string from, string to, int port, string pids)
    {
        string baseDir = Directory.GetParent(serverDir)!.FullName;
        string script = Path.Combine(serverDir, OperatingSystem.IsWindows() ? "relaunch.ps1" : "relaunch.sh");
        File.WriteAllText(script, OperatingSystem.IsWindows() ? WINDOWS_SCRIPT : UNIX_SCRIPT);

        // On Unix it runs in the background under nohup with its output thrown away, so it neither holds the Console's pipe
        // open nor dies when the Console closes.
        ProcessStartInfo startInfo = OperatingSystem.IsWindows()
            ? new("powershell.exe") { ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script } }
            : new("/bin/bash") { ArgumentList = { "-c", "nohup /bin/bash \"$0\" \"$@\" >/dev/null 2>&1 &", script } };
        foreach (string argument in new[] { serverDir, baseDir, from, to, port.ToString(), pids })
            startInfo.ArgumentList.Add(argument);
        startInfo.UseShellExecute = false;
        Process.Start(startInfo)?.WaitForExit(RELAUNCH_START_WAIT_MS);
    }

    // Args: serverDir baseDir fromVersion toVersion port "pid pid". Waits for the pids, opens the app, rolls back if needed.
    private const string UNIX_SCRIPT = """
        #!/bin/bash
        SERVER="$1"; BASE="$2"; FROM="$3"; TO="$4"; PORT="$5"; PIDS="$6"
        LOG="$BASE/autoupdate.log"
        log() { echo "$(date '+%Y-%m-%d %H:%M:%S') $*" >> "$LOG"; }
        trap '' HUP
        log "switching $FROM -> $TO"
        for p in $PIDS; do for i in $(seq 1 120); do kill -0 "$p" 2>/dev/null || break; sleep 1; done; done

        MACAPP=""
        for a in "/Applications/A·R·I.app" "/Applications/A.R.I.app"; do [ -d "$a" ] && MACAPP="$a" && break; done
        copy_app() {   # keep the /Applications copy in step with the version it starts
            [ -n "$MACAPP" ] && [ -d "$SERVER/$1/A.R.I.app" ] || return 0
            rm -rf "$MACAPP.updating" && cp -R "$SERVER/$1/A.R.I.app" "$MACAPP.updating" && rm -rf "$MACAPP" && mv "$MACAPP.updating" "$MACAPP" \
                || { rm -rf "$MACAPP.updating"; log "couldn't replace $MACAPP (it still starts the version in current.txt)"; }
        }
        launch() {
            if [ "$(uname)" = "Darwin" ]; then
                if [ -n "$MACAPP" ]; then open "$MACAPP"; else open "$SERVER/$1/A.R.I.app"; fi
            else
                C=$(find "$SERVER/$1/Console" -maxdepth 1 -type f ! -name "*.*" ! -name "ARI.Core" | head -1)
                if [ -n "$C" ]; then nohup "$C" >/dev/null 2>&1 & else (cd "$SERVER/$1" && APP_INSTALL_ROOT="$SERVER/$1" nohup ./ARI.Core >/dev/null 2>&1 &); fi
            fi
        }
        up() { for i in $(seq 1 90); do curl -s -o /dev/null -m 2 "http://127.0.0.1:$PORT/" && return 0; sleep 2; done; return 1; }

        copy_app "$TO"; launch "$TO"
        if up; then log "$TO is up"; exit 0; fi

        log "$TO didn't answer within 3 minutes; going back to $FROM"
        pkill -f "$SERVER/$TO/" 2>/dev/null; sleep 3
        echo "$FROM" > "$SERVER/current.txt"
        copy_app "$FROM"; launch "$FROM"
        if up; then log "$FROM is back up"; else log "$FROM didn't answer either"; fi
        """;

    private const string WINDOWS_SCRIPT = """
        param($Server, $Base, $From, $To, $Port, $Pids)
        $log = Join-Path $Base "autoupdate.log"
        function Log($m) { Add-Content $log "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $m" }
        Log "switching $From -> $To"
        foreach ($p in ($Pids -split ' ')) { if ($p) { Wait-Process -Id $p -Timeout 120 -ErrorAction SilentlyContinue } }
        function Launch($v) {
            $cmd = Join-Path $Base "ari-launch.cmd"
            if (Test-Path $cmd) { Start-Process $cmd -WindowStyle Hidden; return }
            $console = Get-ChildItem (Join-Path $Server "$v\Console") -Filter *.exe -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike "ARI.Core*" } | Select-Object -First 1
            if ($console) { Start-Process $console.FullName } else { Start-Process (Join-Path $Server "$v\ARI.Core.exe") -WorkingDirectory (Join-Path $Server $v) }
        }
        function Up { for ($i = 0; $i -lt 90; $i++) { try { Invoke-WebRequest "http://127.0.0.1:$Port/" -UseBasicParsing -TimeoutSec 2 | Out-Null; return $true } catch { Start-Sleep 2 } }; return $false }
        Launch $To
        if (Up) { Log "$To is up"; exit 0 }
        Log "$To didn't answer within 3 minutes; going back to $From"
        Get-Process | Where-Object { $_.Path -like (Join-Path $Server "$To\*") } | Stop-Process -Force -ErrorAction SilentlyContinue
        Set-Content (Join-Path $Server "current.txt") $From
        Launch $From
        if (Up) { Log "$From is back up" } else { Log "$From didn't answer either" }
        """;

    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    private static void RemoveOldVersions(ILogger log)
    {
        if (ServerDir() is not { } serverDir)
            return;

        IEnumerable<string> oldVersions = Directory.EnumerateDirectories(serverDir)
            .Select(dir => Path.GetFileName(dir))
            .Where(name => Regex.IsMatch(name, @"^\d+\.\d+\.\d+") && name != BuildInfo.Version)
            .OrderByDescending(name => name, Comparer<string>.Create(UpdateCheck.CompareVersions))
            .Skip(KEEP_VERSIONS - 1);
        foreach (string version in oldVersions)
        {
            try
            {
                Directory.Delete(Path.Combine(serverDir, version), recursive: true);
                log.LogInformation("[AutoUpdate] Removed old version {Version}.", version);
            }
            catch (Exception ex) { log.LogWarning("[AutoUpdate] Couldn't remove {Version}: {Err}", version, ex.Message); }
        }
    }

    private static string Platform() =>
        OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "mac" : "linux";

    private static void Record(ILogger log, string result)
    {
        log.LogInformation("[AutoUpdate] {Result}.", result);
        Remember(result);
    }

    private static void Remember(string result)
    {
        AutoUpdateStore.Update(saved =>
        {
            saved.LastResult = result;
            saved.LastAt = DateTime.UtcNow;
        });
    }

    private static async Task<(int Code, string Output)> Run(string exe, string[] args, CancellationToken ct)
    {
        ProcessStartInfo startInfo = new(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in args)
            startInfo.ArgumentList.Add(argument);

        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Couldn't start {exe}.");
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

    // The relaunch waits for the Console too. Windows has no cheap way to ask, but the Console closes itself on EXIT_CODE anyway.
    private static int? ParentProcessId()
    {
        if (OperatingSystem.IsWindows())
            return null;

        try
        {
            using Process ps = Process.Start(new ProcessStartInfo("ps", $"-o ppid= -p {Environment.ProcessId}") { RedirectStandardOutput = true })!;
            string text = ps.StandardOutput.ReadToEnd().Trim();
            ps.WaitForExit(PARENT_LOOKUP_WAIT_MS);
            return int.TryParse(text, out int ppid) && ppid > 1 ? ppid : null;
        }
        catch { return null; }
    }
    /// ##########################
}
