using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using ARI.API.Auth;
using ARI.API.Setup;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

[Route("api/v1/me")]
[ApiController]
public class MeController(UserStore users) : ControllerBase
{
    [HttpGet]
    public IActionResult Get()
    {
        if (!TryGetUser(out User? user))
            return Unauthorized();
        return Ok(new
        {
            user.Id,
            user.Username,
            Role = user.Role.ToString(),
            user.DisplayName,
            user.MustChangePassword,
            SetupComplete    = user.Role == Role.Admin ? SetupState.SetupComplete : (bool?)null,
            TutorialComplete = user.Role == Role.Admin ? SetupState.TutorialComplete : (bool?)null,
            Sessions = users.GetSessionsForUser(user.Id).Select(s => new
            {
                s.SessionId,
                s.DeviceHint,
                s.IsDesktop,
                LastUsedAt = DateTimeOffset.FromUnixTimeSeconds(s.LastUsedAt).ToString("o"),
                ExpiresAt  = DateTimeOffset.FromUnixTimeSeconds(s.ExpiresAt).ToString("o"),
            }),
        });
    }

    // Changing the username or the password needs the current password.
    // On an encrypted-sign-in account the current password is proved with a fresh SRP exchange (Reauth) and the new one arrives
    // as a verifier, so neither password is ever sent. NewPassword/CurrentPassword remain for accounts not yet upgraded.
    public record ReauthProof(string ChallengeId, string A, string Proof);
    public record MePatch(string? DisplayName, string? Username, string? NewPassword, string? CurrentPassword,
                          ReauthProof? Reauth = null, AuthController.VerifierRequest? NewVerifier = null);

    [HttpPatch]
    public IActionResult Patch([FromBody] MePatch req)
    {
        if (!TryGetUser(out User? user))
            return Unauthorized();

        string? displayName = req.DisplayName?.Trim();
        if (displayName is { Length: 0 })
            return BadRequest(new { error = "Display name cannot be empty." });
        // A name people see must not be someone else's, or a guest could pass as the master user.
        if (displayName is not null && users.GetAll().Any(u => u.Id != user.Id
                && (u.Username.Equals(displayName, StringComparison.OrdinalIgnoreCase) || u.DisplayName.Equals(displayName, StringComparison.OrdinalIgnoreCase))))
            return Conflict(new { error = "Another person already uses that name." });

        string? username = req.Username?.Trim();
        bool changesPassword = req.NewPassword is not null || req.NewVerifier is not null;
        bool changesLogin = username is not null || changesPassword;
        if (changesLogin && !ProvesCurrentPassword(user, req))
            return BadRequest(new { error = "Current password is incorrect." });
        if (req.NewVerifier is not null && !SrpChallenges.ValidVerifier(req.NewVerifier.Salt, req.NewVerifier.Verifier))
            return BadRequest(new { error = "That password setup is not valid." });

        if (username is not null && AccountRules.CheckUsername(username) is { } usernameProblem)
            return BadRequest(new { error = usernameProblem });
        if (req.NewPassword is not null && AccountRules.CheckPassword(req.NewPassword) is { } passwordProblem)
            return BadRequest(new { error = passwordProblem });

        // With a temporary password the one thing to do is replace it.
        if (user.MustChangePassword && !changesPassword)
            return BadRequest(new { error = "Choose a new password first." });
        // A name must not be anyone else's username or display name.
        if (username is not null && !username.Equals(user.Username, StringComparison.OrdinalIgnoreCase)
            && users.GetAll().Any(u => u.Id != user.Id && u.DisplayName.Equals(username, StringComparison.OrdinalIgnoreCase)))
            return Conflict(new { error = "Another person already uses that name." });

        // Everything is checked first, so a refused request changes nothing.
        if (username is not null && !username.Equals(user.Username, StringComparison.Ordinal) && !users.SetUsername(user.Id, username))
            return Conflict(new { error = "That username is already taken." });
        if (displayName is not null)
            users.SetDisplayName(user.Id, displayName);

        string? mySession = User.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti);
        if (changesPassword)
        {
            if (req.NewVerifier is not null)
                users.SetVerifier(user.Id, req.NewVerifier.Salt.ToLowerInvariant(), req.NewVerifier.Verifier.ToLowerInvariant(), mustChange: false);
            else
                users.SetPasswordAsVerifier(user.Id, req.NewPassword!, mustChange: false);
            // The new password is enforced everywhere, so every other device is signed out.
            foreach (UserSession s in users.GetSessionsForUser(user.Id))
                if (s.SessionId != mySession)
                    users.RevokeSession(s.SessionId);
        }

        // The sign-in token carries the old username, so every device signs in again to pick up the new one.
        if (username is not null)
        {
            users.RevokeAllSessionsForUser(user.Id);
            return Ok(new { signInAgain = true, message = "Username updated. Please sign in again." });
        }
        return Ok(new { signInAgain = false });
    }

    [HttpDelete("sessions/{id}")]
    public IActionResult RevokeSession(string id)
    {
        if (!TryGetUser(out User? user))
            return Unauthorized();

        UserSession? session = users.GetSession(id);
        if (session is null || session.UserId != user.Id)
            return NotFound();

        // The session in use is ended with /auth/logout instead.
        string? mySession = User.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti);
        if (session.SessionId == mySession)
            return BadRequest(new { error = "Use /api/v1/auth/logout to end your current session." });

        users.RevokeSession(id);
        return Ok();
    }

    /// ##########################
    ///     Personal access tokens
    /// ##########################

    public record NewToken(string? Name);

    private static object Describe(PersonalToken t) => new
    {
        t.Id, t.Name, t.Prefix,
        CreatedAt  = DateTimeOffset.FromUnixTimeSeconds(t.CreatedAt).ToString("o"),
        LastUsedAt = t.LastUsedAt == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(t.LastUsedAt).ToString("o"),
    };

    [HttpGet("tokens")]
    public IActionResult ListTokens()
    {
        if (!TryGetUser(out User? user))
            return Unauthorized();
        if (AuthMiddleware.UsedPersonalToken(User))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Sign in to manage tokens; a token can't manage tokens." });
        return Ok(users.ListTokens(user.Id).Select(Describe).ToList());
    }

    [HttpPost("tokens")]
    public IActionResult CreateToken([FromBody] NewToken req)
    {
        if (!TryGetUser(out User? user))
            return Unauthorized();
        if (AuthMiddleware.UsedPersonalToken(User))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Sign in to manage tokens; a token can't manage tokens." });
        string name = (req.Name ?? "").Trim();
        if (name.Length is 0 or > 60)
            return BadRequest(new { error = "Give the token a name of 1 to 60 characters, so you can tell it apart later." });
        if (users.CountTokens(user.Id) >= UserStore.MAX_TOKENS_PER_USER)
            return BadRequest(new { error = $"You can have at most {UserStore.MAX_TOKENS_PER_USER} tokens. Delete one you no longer use." });

        string secret = AuthMiddleware.PAT_PREFIX + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        PersonalToken made = users.CreateToken(user.Id, name, AuthMiddleware.HashToken(secret), secret[..(AuthMiddleware.PAT_PREFIX.Length + 4)]);
        // The only time the token itself is ever shown: only its fingerprint is kept.
        return Ok(new { token = secret, details = Describe(made) });
    }

    [HttpDelete("tokens/{id}")]
    public IActionResult DeleteToken(string id)
    {
        if (!TryGetUser(out User? user))
            return Unauthorized();
        if (AuthMiddleware.UsedPersonalToken(User))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Sign in to manage tokens; a token can't manage tokens." });
        return users.RevokeToken(id, user.Id) ? Ok() : NotFound(new { error = "No such token." });
    }

    private bool TryGetUser(out User user)
    {
        user = null!;
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int id))
            return false;
        User? found = users.GetById(id);
        if (found is null)
            return false;
        user = found;
        return true;
    }
    /// ##########################

    // An SRP account proves its password with a fresh exchange; an account not yet upgraded still sends it.
    private static bool ProvesCurrentPassword(User user, MePatch req)
    {
        if (!user.UsesSrp)
            return AuthService.VerifyPassword(req.CurrentPassword ?? "", user.PasswordHash);
        if (req.Reauth is null)
            return false;
        (int userId, byte[] key, byte[] serverProof)? done = SrpChallenges.Finish(req.Reauth.ChallengeId, req.Reauth.A, req.Reauth.Proof);
        return done is not null && done.Value.userId == user.Id;
    }
}
