using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ARI.Common;

namespace ARI.API;

// ServerFs files live on this server under a server-managed folder; RemoteFs files live on the desktop machine.
public enum StorageBackend { ServerFs, RemoteFs }

public record Project(
    string         Id,
    string         Name,
    string         Description,
    string         Instructions,
    DateTime       CreatedAt,
    // Descriptive only (search, sort, LLM context), never mechanically significant.
    string         Category    = "",
    // Only matters for a row from before Backend existed; Create() always sets it.
    [property: JsonConverter(typeof(JsonStringEnumConverter))] StorageBackend Backend = StorageBackend.RemoteFs,
    string?        RootPath    = null,
    // 0 is admin-owned, for rows from before multi-user support.
    int            OwnerId     = 0,
    // auto, dialogue, code, or the id of a control panel pipeline; auto picks by ProjectCodeRules.
    string         ChatPipeline = "auto",
    // Off keeps the files only on the desktop machine.
    bool           ServerCopy   = true);

public class ProjectStore
{
    private readonly string filePath;
    private readonly string threadMapPath;
    private readonly object fileLock = new();

    private static readonly JsonSerializerOptions jsonOpts = new()
    {
        WriteIndented        = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public ProjectStore()
    {
        string dir = Paths.ClientData;
        filePath      = Path.Combine(dir, "Projects.json");
        threadMapPath = Path.Combine(dir, "thread-projects.json");
    }

    /// ##########################
    ///     Projects
    /// ##########################
    public List<Project> GetAll()
    {
        lock (fileLock)
        {
            if (!File.Exists(filePath))
                return new();
            try   { return JsonSerializer.Deserialize<List<Project>>(File.ReadAllText(filePath), jsonOpts) ?? new(); }
            catch { return new(); }
        }
    }

    public Project? Get(string id) => GetAll().FirstOrDefault(p => p.Id == id);

    public List<Project> GetByOwner(int ownerId) => GetAll().Where(p => p.OwnerId == ownerId).ToList();

    public void Add(Project project)
    {
        lock (fileLock)
        {
            List<Project> all = GetAll();
            all.Add(project);
            Save(all);
        }
    }

    public void Update(Project project)
    {
        lock (fileLock)
        {
            List<Project> all = GetAll();
            int idx = all.FindIndex(p => p.Id == project.Id);
            if (idx < 0)
                return;
            all[idx] = project;
            Save(all);
        }
    }

    public void Delete(string id)
    {
        lock (fileLock)
        {
            List<Project> all = GetAll();
            all.RemoveAll(p => p.Id == id);
            Save(all);
        }
    }

    private void Save(List<Project> projects)
        => File.WriteAllText(filePath, JsonSerializer.Serialize(projects, jsonOpts));
    /// ##########################


    /// ##########################
    ///     Server-side project folder (ServerFs backend only)
    /// ##########################
    // Never user-typed; a name collision gets a short suffix of the project id.
    public static bool IsManagedFolder(string? path) =>
        path is not null && Path.GetFullPath(path).StartsWith(Path.GetFullPath(Paths.ServerDir("Projects")) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    public static string CreateServerFolder(string projectId, string projectName)
    {
        string root = Paths.ServerDir("Projects");
        string safeName = SanitizeFolderName(projectName);
        string path = Path.Combine(root, safeName);
        if (Directory.Exists(path))
            path = Path.Combine(root, $"{safeName}-{projectId[..Math.Min(8, projectId.Length)]}");
        Directory.CreateDirectory(path);
        InitAriProject(path);
        return path;
    }

    public static string CreateServerFolderAt(string path)
    {
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(full);
        InitAriProject(full);
        return full;
    }

    // --git-dir=.ariproject so standard git tools never detect it as a repository.
    public static void InitAriProject(string folderPath)
    {
        string ariDir = Path.Combine(folderPath, ".ariproject");
        if (Directory.Exists(ariDir))
            return;

        WriteAriIgnore(folderPath);
        RunGit(folderPath, "init");
        // git add has no --exclude-from, so .ariignore goes into info/exclude.
        SyncExcludeFile(folderPath);
        RunGit(folderPath, "add --all");
        // A brand-new empty folder still needs a first commit.
        (int code, _) = RunGit(folderPath, "commit -m \"Init\"");
        if (code != 0)
            RunGit(folderPath, "commit --allow-empty -m \"Init\"");
    }

    // So a sync carries edits Ari made outside the desktop app back to the desktop.
    public static bool CommitPending(string folderPath)
    {
        if (!Directory.Exists(Path.Combine(folderPath, ".ariproject")))
            return false;
        SyncExcludeFile(folderPath);
        RunGit(folderPath, "add --all");
        if (RunGit(folderPath, "status --porcelain").Output.Trim().Length == 0)
            return false;
        return RunGit(folderPath, $"commit -m \"Ari's changes {DateTime.Now:yyyy-MM-dd HH:mm}\"").ExitCode == 0;
    }

    private static void SyncExcludeFile(string folderPath)
    {
        string ariIgnore = Path.Combine(folderPath, ".ariignore");
        if (!File.Exists(ariIgnore))
            return;
        string infoDir = Path.Combine(folderPath, ".ariproject", "info");
        Directory.CreateDirectory(infoDir);
        File.Copy(ariIgnore, Path.Combine(infoDir, "exclude"), overwrite: true);
    }

    private static void WriteAriIgnore(string folderPath)
    {
        string path = Path.Combine(folderPath, ".ariignore");
        if (File.Exists(path))
            return;
        File.WriteAllText(path, """
            # Inner git repos — tracked by their own remotes, not ARI Project Sync
            **/.git
            # Build outputs
            node_modules/
            bin/
            obj/
            dist/
            devbuild/
            *.user
            .ariproject/
            """);
    }

    // A changed git config could run commands, so nobody may touch ARI's git folders.
    public static bool IsProtectedPath(string relPath)
        => relPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            // Windows ignores trailing dots and spaces, so .ariproject. is the same folder.
            .Select(part => part.TrimEnd('.', ' '))
            .Any(part => part.Contains('~') ||        // ...and short names like ARIPRO~1
                       part.Equals(".ariproject", StringComparison.OrdinalIgnoreCase) || part.Equals(".git", StringComparison.OrdinalIgnoreCase)
                      || part.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase) || part.Equals(".gitmodules", StringComparison.OrdinalIgnoreCase));

    // A link could lead outside the project, so nothing under one is touched.
    public static bool PassesThroughLink(string root, string abs)
    {
        string current = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        foreach (string part in Path.GetRelativePath(current, abs).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null)
                return true;
        }
        return false;
    }

    public static (int ExitCode, string Output) RunGit(string workTree, string arguments)
    {
        if (workTree.Contains('"'))
            return (-1, "That folder name is not allowed.");
        string ariDir = Path.Combine(workTree, ".ariproject");
        string fullArgs = $"-c core.fsmonitor= -c core.hooksPath=/dev/null -c core.symlinks=false -c core.attributesFile=/dev/null -c protocol.ext.allow=never --git-dir=\"{ariDir}\" --work-tree=\"{workTree}\" {arguments}";
        using Process proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName               = "git",
                Arguments              = fullArgs,
                WorkingDirectory       = workTree,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            }
        };
        proc.Start();
        // Both streams at once, so a chatty stderr can't block git.
        Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderr = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(120_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return (-1, "git took too long and was stopped.");
        }
        string output = stdout.Result + stderr.Result;
        return (proc.ExitCode, output.Trim());
    }

    private static string SanitizeFolderName(string name)
    {
        // The folder name ends up in a git command line, so no quotes or other symbols.
        string safe = new string(name.Trim().Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' ? c : '-').ToArray()).Trim('.');
        return safe.Length == 0 ? "project" : safe;
    }
    /// ##########################


    /// ##########################
    ///     Migration
    /// ##########################
    public void MigrateToServerFs()
    {
        lock (fileLock)
        {
            List<Project> all = GetAll();
            bool changed = false;
            for (int i = 0; i < all.Count; i++)
            {
                Project p = all[i];
                // Kept on the desktop only, by choice.
                if (!p.ServerCopy)
                    continue;
                if (p.Backend == StorageBackend.ServerFs && p.RootPath is not null)
                    continue;
                string root = p.RootPath ?? CreateServerFolder(p.Id, p.Name);
                InitAriProject(root);
                all[i]  = p with { Backend = StorageBackend.ServerFs, RootPath = root };
                changed = true;
            }
            if (changed)
                Save(all);
        }
    }
    /// ##########################


    /// ##########################
    ///     Thread → Project mapping (in-memory only — threads don't survive restarts)
    /// ##########################
    // Owned here so the REST path and the tool-call path share the same state.

    private ConcurrentDictionary<string, string>? threadProjects;
    public ConcurrentDictionary<string, string> ThreadProjects
        => threadProjects ??= new ConcurrentDictionary<string, string>(LoadThreadMap());

    public void BindThread(string threadKey, string projectId) => ThreadProjects[threadKey] = projectId;

    public Dictionary<string, string> LoadThreadMap()
    {
        // Threads are in-memory only, so any persisted map is stale.
        if (File.Exists(threadMapPath))
            try { File.Delete(threadMapPath); } catch { /* best-effort */ }
        return new();
    }
    /// ##########################
}
