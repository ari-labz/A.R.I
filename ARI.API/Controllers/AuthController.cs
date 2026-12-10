using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using ARI.API.Auth;
using ARI.Common;
using Microsoft.AspNetCore.Mvc;

namespace ARI.API.Controllers;

[Route("api/v1/auth")]
[ApiController]
public class AuthController(UserStore users, AuthService auth) : ControllerBase
{
    /// ##########################
    ///     Login
    /// ##########################
    // Upgrade carries a new SRP salt and verifier made on the device. An account still on its old bcrypt hash sends it once with its
    // password; from then on only the encrypted SRP sign-in works and the bcrypt hash is gone.
    public record VerifierRequest(string Salt, string Verifier);
    public record LoginRequest(string Username, string Password, string? DeviceHint, bool IsDesktop, VerifierRequest? Upgrade = null);
    public record LoginResponse(string Token, string Role, string DisplayName, bool MustChangePassword);

    private static readonly string dummyHash = AuthService.HashPassword("not-a-real-password");

    [HttpPost("login")]
    public IActionResult Login([FromBody] LoginRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
            return BadRequest(new { error = "Username and password are required." });

        string ip = ClientAddress.Of(HttpContext);

        User? user = users.GetByUsername(req.Username);
        // An account on SRP never accepts its password in a request, so a middleman can't push a device back to the old sign-in.
        if (user is { UsesSrp: true })
            return Unauthorized(new { error = "This account uses encrypted sign-in. Update or reload the app and try again.", encryptedSignIn = true });
        // The same work either way, so the time taken doesn't reveal whether the username exists.
        bool passwordOk = AuthService.VerifyPassword(req.Password, user?.PasswordHash ?? dummyHash);
        if (user is null || !passwordOk)
        {
            int attempts = users.RecordFailedAttempt(ip);
            if (attempts >= 3)
            {
                NotifyLockout(ip, attempts);
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Too many failed attempts. This IP has been locked out." });
            }
            return Unauthorized(new { error = "Invalid username or password.", attemptsRemaining = 3 - attempts });
        }

        users.ClearFailedAttempts(ip);

        if (req.Upgrade is not null)
        {
            if (!SrpChallenges.ValidVerifier(req.Upgrade.Salt, req.Upgrade.Verifier))
                return BadRequest(new { error = "That sign-in upgrade is not valid." });
            users.SetVerifier(user.Id, req.Upgrade.Salt.ToLowerInvariant(), req.Upgrade.Verifier.ToLowerInvariant(), user.MustChangePassword);
            // Sessions made the old way are signed out, so every device comes back through the encrypted sign-in.
            users.RevokeAllSessionsForUser(user.Id);
            return Ok(new { upgraded = true });
        }

        // The old sign-in only switches an account to encrypted sign-in now; it never makes an unencrypted session.
        return StatusCode(StatusCodes.Status426UpgradeRequired, new { error = "Update or reload the app to sign in.", encryptedSignIn = true });
    }
    /// ##########################


    /// ##########################
    ///     Encrypted sign-in (SRP-6a)
    /// ##########################
    public record SrpStartRequest(string Username);
    public record SrpFinishRequest(string ChallengeId, string A, string Proof, string? DeviceHint, bool IsDesktop);

    // Step one: the salt and the server's public value. legacy tells a device the account still needs its one-time upgrade.
    [HttpPost("srp/start")]
    public IActionResult SrpStart([FromBody] SrpStartRequest req)
    {
        string username = (req.Username ?? "").Trim();
        if (username.Length == 0)
            return BadRequest(new { error = "Username is required." });
        // Every real username fits; anything longer gets no challenge, so it can't be used to pile up server state.
        if (username.Length > AccountRules.MAX_USERNAME_LENGTH)
            return BadRequest(new { error = $"Usernames are at most {AccountRules.MAX_USERNAME_LENGTH} characters." });
        User? user = users.GetByUsername(username);
        SrpChallenges.Start start = SrpChallenges.Begin(user, username);
        bool legacy = user is { UsesSrp: false };
        return Ok(new { start.ChallengeId, start.Salt, start.B, legacy, iterations = Srp.PBKDF2_ITERATIONS });
    }

    // Step two: the device's public value and proof. The reply proves the server knew the verifier, and carries the
    // sign-in token sealed with the new device key, so nothing on the wire can lift it.
    [HttpPost("srp/finish")]
    public IActionResult SrpFinish([FromBody] SrpFinishRequest req)
    {
        string ip = ClientAddress.Of(HttpContext);
        (int userId, byte[] key, byte[] serverProof)? done = SrpChallenges.Finish(req.ChallengeId, req.A, req.Proof);
        User? user = done is null ? null : users.GetById(done.Value.userId);
        if (done is null || user is null)
        {
            int attempts = users.RecordFailedAttempt(ip);
            if (attempts >= 3)
            {
                NotifyLockout(ip, attempts);
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Too many failed attempts. This IP has been locked out." });
            }
            return Unauthorized(new { error = "Invalid username or password.", attemptsRemaining = 3 - attempts });
        }
        users.ClearFailedAttempts(ip);

        string sessionId = Guid.NewGuid().ToString();
        string hint      = req.DeviceHint ?? (req.IsDesktop ? "ARI Desktop" : "Browser");
        (string token, UserSession session) = auth.IssueToken(user, sessionId, hint, req.IsDesktop);
        session.E2eeKey = done.Value.key;
        users.CreateSession(session);
        AuthCookie.Set(Response, token, req.IsDesktop, ClientAddress.IsHttps(HttpContext));

        byte[] payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            token, sessionId, role = user.Role.ToString(), displayName = user.DisplayName, mustChangePassword = user.MustChangePassword,
        });
        // Sealed with keys made for the challenge, because the device learns the session id from inside this reply.
        byte[] sealedLogin = E2ee.Seal(E2ee.Derive(done.Value.key, req.ChallengeId).ServerToClient, payload, E2ee.LoginAad(req.ChallengeId));
        return Ok(new { serverProof = Convert.ToHexString(done.Value.serverProof).ToLowerInvariant(), sealedLogin = Convert.ToBase64String(sealedLogin) });
    }
    /// ##########################


    /// ##########################
    ///     Logout
    /// ##########################
    [HttpPost("logout")]
    public IActionResult Logout()
    {
        string? sessionId = User.FindFirstValue(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti);
        if (sessionId is not null)
        {
            users.RevokeSession(sessionId);
            E2ee.Forget(sessionId);
        }
        AuthCookie.Clear(Response);
        return Ok();
    }
    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    private static void NotifyLockout(string ip, int attempts)
    {
        _ = Modules.Llm?.NotifyOwner($"ARI security: IP {ip} locked out after {attempts} failed login attempts.");
    }
    /// ##########################
}
