using System.Security.Claims;
using ARI.API;
using ARI.API.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;

namespace ARI.API.Controllers;

[Route("api/v1/projects")]
[ApiController]
public class ProjectsController(ProjectStore store, ProjectServiceAdapter projects, UserStore users) : ControllerBase
{
    [HttpGet]
    public IActionResult GetAll()
    {
        // Admins see everything, with the owner's name beside each.
        Dictionary<int, string> names = IsAdmin() ? users.GetAll().ToDictionary(u => u.Id, u => u.Username) : [];
        IEnumerable<Project> mine = IsAdmin() ? store.GetAll() : store.GetByOwner(CallerId());
        return Ok(this.Page(mine.Select(p => Shape(p, names)).ToList()));
    }

    // Where it lives on disk, and whose it is, are for admins only.
    private object Shape(Project p, Dictionary<int, string>? names = null)
    {
        // The backend is sent as its name, not the number it is stored as.
        if (!IsAdmin())
            return new { p.Id, p.Name, p.Description, p.Instructions, p.CreatedAt, p.Category, Backend = p.Backend.ToString(), p.ServerCopy };
        string owner = p.OwnerId == 0 ? "admin"
            : names is not null && names.TryGetValue(p.OwnerId, out string? n) ? n
            : users.GetById(p.OwnerId)?.Username ?? "unknown";
        return new { p.Id, p.Name, p.Description, p.Instructions, p.CreatedAt, p.Category, Backend = p.Backend.ToString(), p.RootPath, p.OwnerId, OwnerUsername = owner, p.ChatPipeline, p.ServerCopy };
    }

    [HttpPost]
    public IActionResult Create([FromBody] CreateProjectRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name))
            return BadRequest(new { error = "Name is required." });

        // A desktop project keeps its files on that machine only; a web one keeps them here.
        bool serverCopy = req.ServerCopy ?? true;
        Common.ProjectSummary? summary = projects.Create(req.Name!, req.Category, serverCopy ? "ServerFs" : "RemoteFs");
        if (summary is null)
            return BadRequest(new { error = "Failed to create project." });

        Project? created = store.Get(summary.Id);
        if (created is null)
            return StatusCode(StatusCodes.Status500InternalServerError);

        int ownerId = IsAdmin() ? 0 : CallerId();
        created = created with
        {
            Description  = req.Description?.Trim() ?? created.Description,
            Instructions = req.Instructions?.Trim() ?? created.Instructions,
            OwnerId      = ownerId,
            ChatPipeline = CleanPipeline(req.ChatPipeline) ?? created.ChatPipeline,
            ServerCopy   = serverCopy,
        };
        store.Update(created);

        return Ok(Shape(created));
    }

    [HttpPatch("{id}")]
    public IActionResult Update(string id, [FromBody] CreateProjectRequest req)
    {
        Project? existing = store.Get(id);
        if (existing is null)
            return NotFound();
        if (!CanAccess(existing))
            return StatusCode(StatusCodes.Status403Forbidden);
        if (req.Name is not null && string.IsNullOrWhiteSpace(req.Name))
            return BadRequest(new { error = "Name can't be empty." });

        string name = req.Name?.Trim() ?? existing.Name;
        if (name != existing.Name)
            projects.Rename(id, name);

        Project current = store.Get(id) ?? existing;
        bool serverCopy = req.ServerCopy ?? current.ServerCopy;

        // A folder an admin pointed the project at is theirs, so stopping the server copy is refused rather than deleting it.
        if (!serverCopy && current.ServerCopy && current.RootPath is { } oldRoot)
        {
            if (!ProjectStore.IsManagedFolder(oldRoot))
                return BadRequest(new { error = "This project uses a folder on the server that you chose, so it can't stop keeping a server copy." });
            try { if (Directory.Exists(oldRoot)) Directory.Delete(oldRoot, recursive: true); }
            catch (Exception e)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"Couldn't remove the server's copy: {e.Message}" });
            }
        }

        Project updated = current with
        {
            Description  = req.Description?.Trim() ?? current.Description,
            Instructions = req.Instructions?.Trim() ?? current.Instructions,
            Category     = req.Category?.Trim() ?? current.Category,
            ChatPipeline = CleanPipeline(req.ChatPipeline) ?? current.ChatPipeline,
            ServerCopy   = serverCopy,
            Backend      = serverCopy ? StorageBackend.ServerFs : StorageBackend.RemoteFs,
            RootPath     = serverCopy ? current.RootPath ?? ProjectStore.CreateServerFolder(id, name) : null,
        };
        store.Update(updated);
        return Ok(Shape(updated));
    }

    [HttpDelete("{id}")]
    public IActionResult Delete(string id)
    {
        Project? project = store.Get(id);
        if (project is null)
            return NotFound();
        if (!CanAccess(project))
            return StatusCode(StatusCodes.Status403Forbidden);
        store.Delete(id);
        LLM.ProjectKnowledge.DeleteAll(id);
        // So no thread points at a project that is gone.
        foreach (string key in store.ThreadProjects.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList())
            store.ThreadProjects.TryRemove(key, out _);
        return Ok();
    }

    /// ##########################
    ///     Knowledge
    /// ##########################
    [HttpGet("{id}/knowledge")]
    public IActionResult GetKnowledge(string id)
    {
        if (KnowledgeError(id) is { } error)
            return error;
        return Ok(new { notes = LLM.ProjectKnowledge.List(id), codeMap = LLM.ProjectKnowledge.CodeMap(id) });
    }

    [HttpPut("{id}/knowledge")]
    public IActionResult SaveKnowledge(string id, [FromBody] SaveKnowledgeRequest req)
    {
        if (KnowledgeError(id) is { } error)
            return error;
        if (LLM.ProjectKnowledge.Save(id, req.Title ?? "", req.Text ?? "") is { } problem)
            return BadRequest(new { error = problem });
        return Ok(LLM.ProjectKnowledge.Get(id, req.Title!));
    }

    [HttpDelete("{id}/knowledge")]
    public IActionResult DeleteKnowledge(string id, [FromQuery] string title)
    {
        if (KnowledgeError(id) is { } error)
            return error;
        return LLM.ProjectKnowledge.Delete(id, title ?? "") ? Ok(new { ok = true }) : NotFound(new { error = "No such note." });
    }

    private IActionResult? KnowledgeError(string id) =>
        store.Get(id) is not { } project ? NotFound(new { error = "Project not found." })
        : CanAccess(project) ? null
        : StatusCode(StatusCodes.Status403Forbidden);
    /// ##########################


    /// ##########################
    ///     Files (ServerFs projects only)
    /// ##########################
    private static readonly HashSet<string> hiddenEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ariproject", ".ariignore", ".git",
    };

    [HttpGet("{id}/files")]
    public IActionResult ListFiles(string id, [FromQuery] string path = "")
    {
        (Project? project, string? dir, IActionResult? error) = ResolveDir(id, path);
        if (error is not null)
            return error;

        var entries = Directory.EnumerateFileSystemEntries(dir!)
            .Where(p => !hiddenEntries.Contains(Path.GetFileName(p)))
            .Select(p =>
            {
                bool isDir = Directory.Exists(p);
                FileSystemInfo info = isDir ? new DirectoryInfo(p) : new FileInfo(p);
                return new
                {
                    name = info.Name,
                    isDir,
                    size = isDir ? (long?)null : ((FileInfo)info).Length,
                    modifiedAt = info.LastWriteTimeUtc,
                };
            })
            .OrderByDescending(e => e.isDir).ThenBy(e => e.name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Ok(new { path, entries });
    }

    [HttpGet("{id}/files/content")]
    public IActionResult DownloadFile(string id, [FromQuery] string path)
    {
        Project? project = store.Get(id);
        if (project is null)
            return NotFound();
        if (!CanAccess(project))
            return StatusCode(StatusCodes.Status403Forbidden);
        if (project.Backend != StorageBackend.ServerFs || project.RootPath is null)
            return BadRequest(new { error = "This project has no server filesystem." });

        string? abs = ResolvePath(project.RootPath, path);
        if (abs is null)
            return BadRequest(new { error = "Invalid path." });
        if (!System.IO.File.Exists(abs))
            return NotFound();

        string contentType = "application/octet-stream";
        new FileExtensionContentTypeProvider().TryGetContentType(abs, out string? ct);
        return PhysicalFile(abs, ct ?? contentType, Path.GetFileName(abs));
    }

    [HttpPost("{id}/files")]
    [RequestSizeLimit(100L * 1024 * 1024)]
    public async Task<IActionResult> UploadFiles(string id, [FromQuery] string path = "")
    {
        (Project? project, string? dir, IActionResult? error) = ResolveDir(id, path);
        if (error is not null)
            return error;

        if (Request.Form.Files.Count == 0)
            return BadRequest(new { error = "No files in request." });

        List<string> saved = new();
        foreach (IFormFile file in Request.Form.Files)
        {
            string safeName = Path.GetFileName(file.FileName);
            if (string.IsNullOrWhiteSpace(safeName))
                continue;
            if (safeName is "." or ".." || ProjectStore.IsProtectedPath(safeName))
                return BadRequest(new { error = $"'{safeName}' is not allowed." });
            string dest = Path.Combine(dir!, safeName);
            if (ProjectStore.PassesThroughLink(project!.RootPath!, dest))
                return BadRequest(new { error = $"'{safeName}' is not allowed." });
            await using FileStream fs = System.IO.File.Create(dest);
            await file.CopyToAsync(fs);
            saved.Add(safeName);
        }
        return Ok(new { saved });
    }

    [HttpDelete("{id}/files")]
    public IActionResult DeleteFile(string id, [FromQuery] string path)
    {
        Project? project = store.Get(id);
        if (project is null)
            return NotFound();
        if (!CanAccess(project))
            return StatusCode(StatusCodes.Status403Forbidden);
        if (project.Backend != StorageBackend.ServerFs || project.RootPath is null)
            return BadRequest(new { error = "This project has no server filesystem." });
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest(new { error = "Refusing to delete the project root." });

        string? abs = ResolvePath(project.RootPath, path);
        if (abs is null)
            return BadRequest(new { error = "Invalid path." });

        if (Directory.Exists(abs))
            Directory.Delete(abs, recursive: true);
        else if (System.IO.File.Exists(abs))
            System.IO.File.Delete(abs);
        else
            return NotFound();

        return Ok();
    }

    private (Project?, string?, IActionResult?) ResolveDir(string id, string path)
    {
        Project? project = store.Get(id);
        if (project is null)
            return (null, null, NotFound());
        if (!CanAccess(project))
            return (null, null, StatusCode(StatusCodes.Status403Forbidden));
        if (project.Backend != StorageBackend.ServerFs || project.RootPath is null)
            return (null, null, BadRequest(new { error = "This project has no server filesystem." }));

        string? abs = ResolvePath(project.RootPath, path);
        if (abs is null)
            return (null, null, BadRequest(new { error = "Invalid path." }));
        if (!Directory.Exists(abs))
            return (null, null, NotFound(new { error = "Directory not found." }));

        return (project, abs, null);
    }

    // Refuses traversal outside the project root.
    private static string? ResolvePath(string root, string relPath)
    {
        string abs = Path.GetFullPath(Path.Combine(root, relPath ?? ""));
        string rootFull = Path.GetFullPath(root);
        if (abs != rootFull && !abs.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return null;
        // ARI's own git bookkeeping is off limits, and so is any link pointing outside the project.
        if (ProjectStore.IsProtectedPath(Path.GetRelativePath(rootFull, abs)))
            return null;
        if (ProjectStore.PassesThroughLink(rootFull, abs))
            return null;
        return abs;
    }
    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    private bool IsAdmin() => User.IsAdmin();

    private int CallerId()
    {
        string? sub = User.FindFirstValue(ClaimTypes.NameIdentifier);
        // -1 matches no owner; 0 means the admin.
        return int.TryParse(sub, out int id) ? id : -1;
    }

    // An id that later stops existing falls back to "auto" when a chat is made.
    private static string? CleanPipeline(string? id) =>
        id?.Trim() is { Length: > 0 and <= 80 } t && t.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ? t.ToLowerInvariant() : null;

    private bool CanAccess(Project p) => IsAdmin() || p.OwnerId == CallerId();
    /// ##########################
}

public record SaveKnowledgeRequest(string? Title, string? Text);

public record CreateProjectRequest(
    string? Name, string? Description, string? Instructions,
    string? Category, string? ChatPipeline = null, bool? ServerCopy = null);
