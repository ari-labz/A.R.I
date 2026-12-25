using ARI.API.Auth;
using ARI.BrainVault;
using ARI.Common;
using ARI.LLM;
using Microsoft.Extensions.Logging;

namespace ARI.API;

// ProjectsController delegates here too, so the REST path and the tool-call path behave the same.
public class ProjectServiceAdapter(ProjectStore store, Microsoft.AspNetCore.Http.IHttpContextAccessor? http = null) : IProjectService
{
    // The brain is the owner's memory, so a guest or an unsafe name never writes a note into it.
    private bool MayWriteBrainNote(string name)
        => SafeNames.IsSafe(name) && (http?.HttpContext?.User is not { Identity.IsAuthenticated: true } user || user.IsAdmin());

    public IReadOnlyList<ProjectSummary> List() => store.GetAll().Select(ToSummary).ToList();

    public ProjectSummary? Create(string name, string? category, string? backend = null, string? path = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        string id = Guid.NewGuid().ToString("N");
        string trimmedName = name.Trim();
        StorageBackend resolvedBackend;
        string? rootPath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            // An explicit path always means direct server disk access, whatever backend was also passed.
            resolvedBackend = StorageBackend.ServerFs;
            rootPath        = ProjectStore.CreateServerFolderAt(path);
        }
        else
        {
            resolvedBackend = Enum.TryParse(backend, ignoreCase: true, out StorageBackend explicitBackend)
                ? explicitBackend
                : StorageBackend.ServerFs;
            rootPath = resolvedBackend == StorageBackend.ServerFs ? ProjectStore.CreateServerFolder(id, trimmedName) : null;
        }

        Project project = new(
            Id:           id,
            Name:         trimmedName,
            Description:  "",
            Instructions: "",
            CreatedAt:    DateTime.UtcNow,
            Category:     category?.Trim() ?? "",
            Backend:      resolvedBackend,
            RootPath:     rootPath);

        store.Add(project);
        if (MayWriteBrainNote(project.Name))
            EnsureBrainNote(project);
        if (Modules.Llm is LLMModule llm)
            llm.BroadcastProjectsChanged();
        return ToSummary(project);
    }

    public bool Rename(string id, string newName)
    {
        Project? existing = store.Get(id);
        if (existing is null || string.IsNullOrWhiteSpace(newName))
            return false;
        string trimmed = newName.Trim();
        if (trimmed == existing.Name)
            return true;

        store.Update(existing with { Name = trimmed });
        if (MayWriteBrainNote(trimmed))
            RenameBrainNote(existing.Name, trimmed);
        return true;
    }

    public bool SetPath(string id, string path)
    {
        Project? existing = store.Get(id);
        if (existing is null || string.IsNullOrWhiteSpace(path))
            return false;

        string rootPath = ProjectStore.CreateServerFolderAt(path);
        store.Update(existing with { Backend = StorageBackend.ServerFs, RootPath = rootPath });
        if (Modules.Llm is LLMModule llm)
            llm.BroadcastProjectsChanged();
        return true;
    }

    public bool BindThread(string threadKey, string projectId)
    {
        Project? project = store.Get(projectId);
        if (project is null)
            return false;
        // A desktop-linked chat keeps its folder on the user's computer; binding would swap the file tools to the server project.
        if (Modules.Llm is LLMModule linked && linked.Threads.TryGetValue(threadKey, out LLM.Thread? chat) && chat.DesktopConnected)
            return false;

        store.BindThread(threadKey, projectId);
        if (Modules.Llm is LLMModule llm)
        {
            bool isVault = project.RootPath is { } rp && Directory.Exists(Path.Combine(rp, ".obsidian"));
            llm.BindProjectContext(threadKey, project.RootPath, isVault, project.Name, project.Id);
            llm.BroadcastThreadBound(threadKey, projectId);
        }
        return true;
    }

    private static ProjectSummary ToSummary(Project p) => new(p.Id, p.Name, p.Category, p.Backend.ToString());

    /// ##########################
    ///     Brain note (Projects/[Name])
    /// ##########################
    // Structural fields only: the summary is Engram's to tend and is never overwritten here.

    private static void EnsureBrainNote(Project project)
    {
        if (!Brain.Ready)
            return;
        try
        {
            if (Brain.GetNote("Projects") is null)
                Brain.AddNote("Projects", "Hub for every project Ari knows about.", Array.Empty<string>(), type: NoteTypes.HUB);
            Brain.AddNote($"Projects/{project.Name}", ProjectNoteBody(project), Array.Empty<string>(), type: "project");
            // Idempotent, so it's safe even if other hubs are missing member links too.
            GraphMaintenance.EnsureHubChildLinks();
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning(ex, "[Projects] Failed to create brain note for project '{Name}'.", project.Name);
        }
    }

    private static void RenameBrainNote(string oldName, string newName)
    {
        if (!Brain.Ready)
            return;
        try
        {
            Note? existing = Brain.GetNote(oldName);
            // The brain may not have been ready when the project was created.
            if (existing is null)
                return;
            Brain.EditNote(oldName, existing.Content, existing.Aliases, newName: $"Projects/{newName}", type: "project");
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning(ex, "[Projects] Failed to rename brain note '{Old}' -> '{New}'.", oldName, newName);
        }
    }

    private static string ProjectNoteBody(Project project) =>
        $"Category: {(project.Category.Length > 0 ? project.Category : "none")}\n" +
        $"Storage: {project.Backend}\n\n" +
        "(No summary yet — Ari will fill this in as we discuss the project.)\n\n" +
        "[[Projects]]\n";
    /// ##########################
}
