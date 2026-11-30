using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ARI.LLM;

/// <summary>After a batch of file edits in a bound project, checks the changed files the quick way and tells Ari what broke, so she
/// fixes errors now rather than assuming her edit was right. TypeScript (tsc --noEmit on the nearest tsconfig), Python (compile),
/// JSON (parse). C# is too slow to build after every batch: she is reminded to run build_project instead. Silent when all is well.</summary>
internal static class EditChecks
{
    private static readonly TimeSpan limit = TimeSpan.FromSeconds(60);

    internal static async Task<string?> Run(IReadOnlyCollection<string> absFiles, string root, CancellationToken ct)
    {
        List<string> problems = new();
        bool csharp = false;

        foreach (string f in absFiles.Where(File.Exists))
        {
            string ext = Path.GetExtension(f).ToLowerInvariant();
            string rel = Path.GetRelativePath(root, f);
            if (ext == ".json")
            {
                try { using JsonDocument _ = JsonDocument.Parse(await File.ReadAllTextAsync(f, ct), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
                catch (JsonException ex) { problems.Add($"`{rel}`: not valid JSON: {ex.Message}"); }
            }
            else if (ext == ".py")
            {
                string py = await Common.PythonRuntime.Default(ct);
                (int code, string output) = await Exec(py, root, ct, "-m", "py_compile", f);
                if (code != 0 && output.Length > 0) problems.Add($"`{rel}`: {Trim(output)}");
            }
            else if (ext is ".cs" or ".csproj")
                csharp = true;
        }

        // One tsc run per tsconfig, reporting only errors in the files she changed.
        foreach (IGrouping<string, string> group in absFiles.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".ts" or ".tsx")
                     .GroupBy(f => Nearest(f, root, "tsconfig.json") ?? "").Where(g => g.Key.Length > 0))
        {
            string dir = Path.GetDirectoryName(group.Key)!;
            string tsc = Path.Combine(dir, "node_modules", ".bin", "tsc");
            // dependencies not installed: nothing to check against
            if (!File.Exists(tsc))
                continue;
            (int code, string output) = await Exec(tsc, dir, ct, "--noEmit", "-p", group.Key, "--pretty", "false");
            if (code == 0)
                continue;
            HashSet<string> mine = group.Select(f => Path.GetRelativePath(dir, f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<string> lines = output.Split('\n').Where(l => mine.Any(m => l.StartsWith(m + "(", StringComparison.OrdinalIgnoreCase))).Take(20).ToList();
            if (lines.Count > 0)
                problems.Add("TypeScript errors in files you changed:\n" + string.Join("\n", lines.Select(l => "  " + l.Trim())));
        }

        StringBuilder sb = new();
        if (problems.Count > 0)
            sb.Append("[System: checked the files you just changed and found errors. Fix them before you carry on or reply:\n" + string.Join("\n", problems) + "]");
        if (csharp)
            sb.Append((sb.Length > 0 ? "\n" : "") + "[System: you changed C# files. Run build_project before you tell the user it works.]");
        return sb.Length == 0 ? null : sb.ToString();
    }

    private static string? Nearest(string file, string root, string name)
    {
        for (string? d = Path.GetDirectoryName(file); d is not null && d.StartsWith(root, StringComparison.OrdinalIgnoreCase); d = Path.GetDirectoryName(d))
            if (File.Exists(Path.Combine(d, name)))
                return Path.Combine(d, name);
        return null;
    }

    private static string Trim(string s) { s = s.Trim(); return s.Length > 800 ? s[..800] + "…" : s; }

    private static async Task<(int Code, string Output)> Exec(string exe, string cwd, CancellationToken ct, params string[] args)
    {
        ProcessStartInfo psi = ProcessRunner.Prepare(new ProcessStartInfo(exe), cwd);
        foreach (string a in args) psi.ArgumentList.Add(a);
        try
        {
            ProcessRunner.Result r = await ProcessRunner.Run(psi, limit, ct);
            return (r.ExitCode, r.Output.Trim());
        }
        catch { return (0, ""); }   // the checker itself couldn't run: say nothing rather than a false alarm
    }
}
