using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using ARI.API.Auth;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

// Git bundles over HTTP rather than the full smart protocol, so sync needs nothing but ARI's own API.
[Route("api/v1/projects/{id}/sync")]
[ApiController]
public class ProjectSyncController(ProjectStore store) : ControllerBase
{
    // The value goes on a git command line, so anything but a plain commit id (say, one starting "--") is refused.
    private static bool IsCommitId(string? value)
        => string.IsNullOrWhiteSpace(value) || System.Text.RegularExpressions.Regex.IsMatch(value, "^[0-9a-fA-F]{7,40}$");

    /// ##########################
    ///     Status
    /// ##########################
    [HttpGet("status")]
    public IActionResult GetStatus(string id, [FromQuery] string? clientSha)
    {
        Project? project = store.Get(id);
        if (project is null)
            return NotFound();
        if (!CanAccess(project))
            return StatusCode(StatusCodes.Status403Forbidden);
        if (project.RootPath is not { } root)
            return BadRequest(new { error = "Project has no server folder." });
        if (!IsCommitId(clientSha))
            return BadRequest(new { error = "clientSha must be a commit id (7 to 40 hex digits)." });

        // So the desktop sees Ari's edits as changes to pull.
        CommitPending(id, root);
        (int shaCode, string? serverSha) = ProjectStore.RunGit(root, "rev-parse HEAD");
        serverSha = shaCode == 0 && System.Text.RegularExpressions.Regex.IsMatch(serverSha.Trim(), "^[0-9a-f]{40}$") ? serverSha.Trim() : "";

        int ahead = 0, behind = 0;
        // A commit the server has never seen means the client has work to push.
        bool clientKnown = string.IsNullOrWhiteSpace(clientSha) || ProjectStore.RunGit(root, $"cat-file -e {clientSha}^{{commit}}").ExitCode == 0;
        if (serverSha.Length == 40 && !clientKnown)
            ahead = 1;
        if (serverSha.Length == 40 && clientKnown && !string.IsNullOrWhiteSpace(clientSha) && clientSha != serverSha)
        {
            (int _, string? aheadStr) = ProjectStore.RunGit(root,
                $"rev-list --count {serverSha}..{clientSha}");
            (int _, string? behindStr) = ProjectStore.RunGit(root,
                $"rev-list --count {clientSha}..{serverSha}");
            int.TryParse(aheadStr.Trim(), out ahead);
            int.TryParse(behindStr.Trim(), out behind);
        }

        // The filesystem, not the git index, which can be empty while files are present.
        bool hasContent = Directory.EnumerateFileSystemEntries(root)
            .Any(e => {
                string name = Path.GetFileName(e);
                return name is not (".ariignore" or ".ariproject" or ".DS_Store");
            });

        return Ok(new { serverSha, clientSha, ahead, behind, hasContent });
    }
    /// ##########################


    /// ##########################
    ///     Pull (server → client)
    /// ##########################
    // With no clientSha it bundles everything, for a first clone.
    [HttpGet("pull")]
    public IActionResult Pull(string id, [FromQuery] string? clientSha)
    {
        Project? project = store.Get(id);
        if (project is null)
            return NotFound();
        if (!CanAccess(project))
            return StatusCode(StatusCodes.Status403Forbidden);
        if (project.RootPath is not { } root)
            return BadRequest(new { error = "Project has no server folder." });
        if (!IsCommitId(clientSha))
            return BadRequest(new { error = "clientSha must be a commit id (7 to 40 hex digits)." });
        if (!Directory.Exists(Path.Combine(root, ".ariproject")))
            return Conflict(new { error = "This project has no sync history yet." });
        CommitPending(id, root);

        string tmp = Path.GetTempFileName();
        try
        {
            string bundleArgs = string.IsNullOrWhiteSpace(clientSha)
                ? $"bundle create \"{tmp}\" --all"
                : $"bundle create \"{tmp}\" {clientSha}..HEAD";

            (int code, string? output) = ProjectStore.RunGit(root, bundleArgs);
            if (code != 0)
                return BadRequest(new { error = $"Bundle failed: {output}" });

            byte[] bytes = System.IO.File.ReadAllBytes(tmp);
            return File(bytes, "application/octet-stream", "ari-project.bundle");
        }
        finally
        {
            if (System.IO.File.Exists(tmp))
                System.IO.File.Delete(tmp);
        }
    }
    /// ##########################


    /// ##########################
    ///     Push (client → server)
    /// ##########################
    [HttpPost("push")]
    [RequestSizeLimit(200L * 1024 * 1024)]
    public async Task<IActionResult> Push(string id)
    {
        Project? project = store.Get(id);
        if (project is null)
            return NotFound();
        if (!CanAccess(project))
            return StatusCode(StatusCodes.Status403Forbidden);
        if (project.RootPath is not { } root)
            return BadRequest(new { error = "Project has no server folder." });

        // So two uploads can't interleave their git steps.
        SemaphoreSlim gate = pushLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        string tmp = Path.GetTempFileName();
        try
        {
            // The reset below would wipe Ari's uncommitted edits; as a commit, a push that lacks them is refused as a conflict.
            ProjectStore.CommitPending(root);
            using (FileStream fs = System.IO.File.OpenWrite(tmp))
                await Request.Body.CopyToAsync(fs);

            // Git refuses to fetch into the checked-out branch, so this goes into a scratch ref.
            ProjectStore.RunGit(root, "branch -D ari/incoming");
            (int fetchCode, string? fetchOut) = ProjectStore.RunGit(root, $"fetch \"{tmp}\" HEAD:refs/heads/ari/incoming");
            if (fetchCode != 0)
                return BadRequest(new { error = $"Fetch failed: {fetchOut}" });

            // A changed git config can make git run a command, and a link could point outside the project.
            (int treeCode, string tree) = ProjectStore.RunGit(root, "ls-tree -r -z refs/heads/ari/incoming");
            bool unsafeTree = treeCode != 0 || tree.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(line =>
                line.StartsWith("120000") || line.StartsWith("160000") || ProjectStore.IsProtectedPath(line[(line.IndexOf('\t') + 1)..]));
            if (unsafeTree)
            {
                ProjectStore.RunGit(root, "branch -D ari/incoming");
                return BadRequest(new { error = "That push contains links, submodules or ARI's own folders, which are not allowed." });
            }

            // Otherwise newer server work would be silently thrown away.
            bool serverHasHistory = ProjectStore.RunGit(root, "rev-parse --verify --quiet HEAD").ExitCode == 0;
            if (serverHasHistory && ProjectStore.RunGit(root, "merge-base --is-ancestor HEAD refs/heads/ari/incoming").ExitCode != 0)
            {
                ProjectStore.RunGit(root, "branch -D ari/incoming");
                return Conflict(new { error = "The server has changes this push does not include. Pull first, then push again." });
            }

            ProjectStore.RunGit(root, "symbolic-ref HEAD refs/heads/main");
            (int resetCode, string? resetOut) = ProjectStore.RunGit(root, "reset --hard refs/heads/ari/incoming");
            if (resetCode != 0)
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = $"Reset failed: {resetOut}" });
            ProjectStore.RunGit(root, "branch -D ari/incoming");

            (int _, string? newSha) = ProjectStore.RunGit(root, "rev-parse HEAD");
            return Ok(new { serverSha = newSha.Trim() });
        }
        finally
        {
            if (System.IO.File.Exists(tmp))
                System.IO.File.Delete(tmp);
            gate.Release();
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> pushLocks = new();

    // Under the project's lock, so it never runs during a push.
    private static void CommitPending(string id, string root)
    {
        SemaphoreSlim gate = pushLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try { ProjectStore.CommitPending(root); }
        finally { gate.Release(); }
    }
    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    private bool CanAccess(Project p)
    {
        if (User.IsAdmin())
            return true;
        string? sub = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return int.TryParse(sub, out int callerId) && p.OwnerId == callerId;
    }
    /// ##########################
}
