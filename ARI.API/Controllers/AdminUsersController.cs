using ARI.Common;
using System.Security.Claims;
using ARI.API.Auth;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

// Admin-only by living under /api/v1/admin/.
[Route("api/v1/admin/users")]
[ApiController]
public class AdminUsersController(UserStore users) : ControllerBase
{
    /// ##########################
    ///     User list
    /// ##########################
    [HttpGet]
    public IActionResult ListUsers()
    {
        return Ok(this.Page(users.GetAll().Select(u => new
        {
            u.Id,
            u.Username,
            Role = u.Role.ToString(),
            u.DisplayName,
            u.MustChangePassword,
            Note         = UserNotes.Get(u.Id.ToString()),
            IsMaster     = u.Id.ToString() == Common.Shared.MasterUserId,
            CreatedAt    = DateTimeOffset.FromUnixTimeSeconds(u.CreatedAt).ToString("o"),
            LastActiveAt = u.LastActiveAt == 0 ? null : (string?)DateTimeOffset.FromUnixTimeSeconds(u.LastActiveAt).ToString("o"),
        }).ToList()));
    }
    /// ##########################


    /// ##########################
    ///     Create user
    /// ##########################
    public record CreateUserRequest(string Username, string? Password, string Role, AuthController.VerifierRequest? Verifier = null);

    [HttpPost]
    public IActionResult CreateUser([FromBody] CreateUserRequest req)
    {
        Role role = req.Role == nameof(Role.Admin) ? Role.Admin : Role.Guest;

        string username = (req.Username ?? "").Trim();
        if (AccountRules.CheckUsername(username) is { } usernameProblem)
            return BadRequest(new { error = usernameProblem });
        if (req.Verifier is null && AccountRules.CheckPassword(req.Password) is { } passwordProblem)
            return BadRequest(new { error = passwordProblem });
        if (req.Verifier is not null && !SrpChallenges.ValidVerifier(req.Verifier.Salt, req.Verifier.Verifier))
            return BadRequest(new { error = "That password setup is not valid." });
        if (users.GetByUsername(username) is not null || users.GetAll().Any(u => u.DisplayName.Equals(username, StringComparison.OrdinalIgnoreCase)))
            return Conflict(new { error = "A user with that username already exists." });

        User user = users.CreateUser(username, "", role, displayName: username);
        if (req.Verifier is not null)
            users.SetVerifier(user.Id, req.Verifier.Salt.ToLowerInvariant(), req.Verifier.Verifier.ToLowerInvariant(), mustChange: true);
        else
            users.SetPasswordAsVerifier(user.Id, req.Password!, mustChange: true);
        return Ok(new { user.Id, user.Username, Role = user.Role.ToString() });
    }
    /// ##########################


    /// ##########################
    ///     Change a person's account (today: an admin sets a new temporary password)
    /// ##########################
    public record ChangeUserRequest(string? NewPassword, AuthController.VerifierRequest? NewVerifier = null, string? Note = null);

    [HttpPatch("{id:int}")]
    public IActionResult ChangeUser(int id, [FromBody] ChangeUserRequest req)
    {
        User? user = users.GetById(id);
        if (user is null)
            return NotFound();
        // Resetting the master user's password would hand over the account that owns the brain, dreams and Discord link.
        if (id.ToString() == Common.Shared.MasterUserId && User.FindFirstValue(ClaimTypes.NameIdentifier) != id.ToString())
            return BadRequest(new { error = "Only the master user can change the master user's password." });

        if (req.Note is { Length: > UserNotes.MAX_CHARS })
            return BadRequest(new { error = $"That note is too long ({UserNotes.MAX_CHARS} characters at most)." });
        if (req.Note is not null)
            UserNotes.Set(id.ToString(), req.Note);
        if (req.NewPassword is null && req.NewVerifier is null && req.Note is not null)
            return Ok();

        if (req.NewPassword is null && req.NewVerifier is null)
            return BadRequest(new { error = "Nothing to change." });
        if (req.NewVerifier is not null)
        {
            if (!SrpChallenges.ValidVerifier(req.NewVerifier.Salt, req.NewVerifier.Verifier))
                return BadRequest(new { error = "That password setup is not valid." });
            users.SetVerifier(id, req.NewVerifier.Salt.ToLowerInvariant(), req.NewVerifier.Verifier.ToLowerInvariant(), mustChange: true);
        }
        else
        {
            if (AccountRules.CheckPassword(req.NewPassword) is { } passwordProblem)
                return BadRequest(new { error = passwordProblem });
            users.SetPasswordAsVerifier(id, req.NewPassword!, mustChange: true);
        }
        users.RevokeAllSessionsForUser(id);
        return Ok();
    }
    /// ##########################


    /// ##########################
    ///     Revoke user
    /// ##########################
    [HttpDelete("{id:int}")]
    public IActionResult DeleteUser(int id)
    {
        string? myIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (int.TryParse(myIdStr, out int myId) && myId == id)
            return BadRequest(new { error = "You cannot delete your own account." });

        User? user = users.GetById(id);
        if (user is null)
            return NotFound(new { error = "No such account." });
        if (id.ToString() == Common.Shared.MasterUserId)
            return BadRequest(new { error = "The master user account cannot be deleted." });

        users.RevokeAllSessionsForUser(id);
        users.DeleteUser(id);
        UserNotes.Set(id.ToString(), "");
        return Ok();
    }
    /// ##########################


    /// ##########################
    ///     Sessions (admin view)
    /// ##########################
    [HttpGet("/api/v1/admin/sessions")]
    public IActionResult AllSessions()
    {
        return Ok(this.Page(users.GetAllActiveSessions().Select(s => new
        {
            s.SessionId,
            s.UserId,
            s.DeviceHint,
            s.IsDesktop,
            LastUsedAt = DateTimeOffset.FromUnixTimeSeconds(s.LastUsedAt).ToString("o"),
            ExpiresAt  = DateTimeOffset.FromUnixTimeSeconds(s.ExpiresAt).ToString("o"),
        }).ToList()));
    }

    [HttpDelete("/api/v1/admin/sessions/{id}")]
    public IActionResult RevokeSession(string id)
    {
        UserSession? session = users.GetSession(id);
        if (session is null)
            return NotFound(new { error = "No such session." });
        // Only the master user may sign the master user out.
        if (session.UserId.ToString() == Common.Shared.MasterUserId && User.FindFirstValue(ClaimTypes.NameIdentifier) != session.UserId.ToString())
            return BadRequest(new { error = "Only the master user can end the master user's sessions." });
        users.RevokeSession(id);
        return Ok();
    }
    /// ##########################


    /// ##########################
    ///     Personal access tokens (admin view)
    /// ##########################
    // Never the tokens themselves: enough for an admin to see what has access and cut it off.
    [HttpGet("/api/v1/admin/tokens")]
    public IActionResult AllTokens()
    {
        Dictionary<int, string> names = users.GetAll().ToDictionary(u => u.Id, u => u.Username);
        return Ok(this.Page(users.ListTokens().Select(t => new
        {
            t.Id, t.Name, t.Prefix, t.UserId,
            Username   = names.TryGetValue(t.UserId, out string? n) ? n : "unknown",
            CreatedAt  = DateTimeOffset.FromUnixTimeSeconds(t.CreatedAt).ToString("o"),
            LastUsedAt = t.LastUsedAt == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(t.LastUsedAt).ToString("o"),
        }).ToList()));
    }

    [HttpDelete("/api/v1/admin/tokens/{id}")]
    public IActionResult RevokeToken(string id)
        => users.RevokeToken(id) ? Ok() : NotFound(new { error = "No such token." });
    /// ##########################


    /// ##########################
    ///     IP Blocklist
    /// ##########################
    [HttpGet("/api/v1/admin/blocklist")]
    public IActionResult GetBlocklist()
    {
        return Ok(this.Page(users.GetBlockedIps().Select(b => new
        {
            b.Ip,
            BlockedAt      = DateTimeOffset.FromUnixTimeSeconds(b.BlockedAt).ToString("o"),
            b.FailedAttempts,
        }).ToList()));
    }

    [HttpDelete("/api/v1/admin/blocklist/{id}")]
    public IActionResult UnblockIp(string id)
    {
        return users.UnblockIp(id) ? Ok() : NotFound(new { error = "That address is not blocked." });
    }
    /// ##########################
}
