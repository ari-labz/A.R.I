using System.Security.Claims;

namespace ARI.API.Auth;

public class User
{
    public int Id { get; set; }
    public string Username           { get; set; } = "";
    public string PasswordHash       { get; set; } = "";
    public Role Role { get; set; } = Role.Guest;
    public string DisplayName        { get; set; } = "";
    public bool MustChangePassword { get; set; }
    public long CreatedAt { get; set; }
    public long LastActiveAt { get; set; }
}

// A long-lived key a person makes for a script; only its hash is stored.
public class PersonalToken
{
    public string Id         { get; set; } = "";
    public int UserId { get; set; }
    public string Name       { get; set; } = "";
    // Enough to tell tokens apart, not enough to use one.
    public string Prefix     { get; set; } = "";
    public long CreatedAt { get; set; }
    public long LastUsedAt { get; set; }
}

public class UserSession
{
    public string SessionId  { get; set; } = "";
    public int UserId { get; set; }
    public long ExpiresAt { get; set; }
    public string DeviceHint { get; set; } = "";
    public bool IsDesktop { get; set; }
    public long LastUsedAt { get; set; }
}

public class BlockedIp
{
    public string Ip             { get; set; } = "";
    public long BlockedAt { get; set; }
    public int FailedAttempts { get; set; }
}

// Stored and carried in tokens by name, so the text on disk and in claims is exactly "Admin" or "Guest".
public enum Role { Guest, Admin }

public static class ClaimsPrincipalRoles
{
    public static bool IsAdmin(this ClaimsPrincipal user) => user.IsInRole(nameof(Role.Admin));
}
