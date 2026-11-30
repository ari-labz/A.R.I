namespace ARI.Common;

public record ProjectSummary(string Id, string Name, string Category, string Backend);

// Lives here so ARI.LLM can use projects without depending on ARI.API, which already depends on ARI.LLM.
public interface IProjectService
{
    IReadOnlyList<ProjectSummary> List();

    // backend is "ServerFs" or "RemoteFs" (null means ServerFs); a path binds the project straight to that folder, as SetPath does.
    ProjectSummary? Create(string name, string? category, string? backend = null, string? path = null);

    bool Rename(string id, string newName);

    // Forces the project onto ServerFs: the server reads and writes the folder itself, with no desktop app involved.
    bool SetPath(string id, string path);

    // Takes effect at once, so she can use the project's tools in the same turn she bound it.
    bool BindThread(string threadKey, string projectId);
}
