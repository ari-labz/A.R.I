using System.Diagnostics;
using ARI.Common;

namespace ARI.LLM;

internal static class AriGit
{
    private const string REJECTED_TOKEN = "Invalid username or token";

    internal const string NAME  = "A.R.I";
    internal const string EMAIL = "A.R.I@Xywren.net";
    internal static string Identity => $"{NAME} <{EMAIL}>";

    internal static (int Code, string Out, string Err) Commit(string workDir, string message, IEnumerable<string>? extraArgs = null)
    {
        List<string> args = new();
        // A fresh install with no git identity would reject the commit.
        (int _, string configuredEmail, string _) = Run(workDir, ["config", "user.email"]);
        if (string.IsNullOrWhiteSpace(configuredEmail))
            args.AddRange(["-c", $"user.name={NAME}", "-c", $"user.email={EMAIL}"]);

        args.AddRange(["commit", "-F", "-"]);
        if (GitHubStore.Get().CommitAs == CommitIdentity.Author)
            args.Add($"--author={Identity}");
        else if (!message.Contains($"Co-Authored-By: {Identity}", StringComparison.OrdinalIgnoreCase))
            message = $"{message.TrimEnd()}\n\nCo-Authored-By: {Identity}";
        if (extraArgs is not null)
            args.AddRange(extraArgs);

        return Run(workDir, args.ToArray(), message);
    }

    internal static (int Code, string Out, string Err) Run(string workDir, string[] args, string? stdin = null)
    {
        if (GitHubStore.ResolveToken() is not { Length: > 0 } token)
            return Start(workDir, args, stdin);

        string basic = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"x-access-token:{token}"));
        (int code, string output, string error) = Start(workDir, ["-c", $"http.https://github.com/.extraheader=AUTHORIZATION: basic {basic}", .. args], stdin);
        if (code == 0 || !error.Contains(REJECTED_TOKEN, StringComparison.Ordinal))
            return (code, output, error);

        // GitHub turns away a revoked token even for a public repo, so it is dropped and retried.
        (int retryCode, string retryOutput, string retryError) = Start(workDir, args, stdin);
        if (retryCode == 0)
            return (retryCode, retryOutput, retryError);
        return (code, output, $"{error}\nThe GitHub token ARI has was rejected (it may have been revoked or have expired). Reconnect GitHub on the control panel's GitHub page.");
    }

    private static (int Code, string Out, string Err) Start(string workDir, string[] args, string? stdin)
    {
        ProcessStartInfo psi = new()
        {
            FileName               = "git",
            WorkingDirectory       = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            RedirectStandardInput  = stdin is not null,
            UseShellExecute        = false,
        };
        // Never hang waiting for a password nobody will type.
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using Process proc = Process.Start(psi)!;
        if (stdin is not null)
        {
            proc.StandardInput.Write(stdin);
            proc.StandardInput.Close();
        }
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        return (proc.ExitCode, outTask.Result.Trim(), errTask.Result.Trim());
    }
}
