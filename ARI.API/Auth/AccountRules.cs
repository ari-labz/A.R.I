using System.Text.RegularExpressions;

namespace ARI.API.Auth;

// The one rule for usernames and passwords, used everywhere an account is made or changed.
public static class AccountRules
{
    public const int MIN_PASSWORD_LENGTH = 8;
    public const int MIN_USERNAME_LENGTH = 2;
    public const int MAX_USERNAME_LENGTH = 50;
    public const int MAX_PASSWORD_LENGTH = 50;

    private static readonly Regex usernamePattern = new(@"^[a-zA-Z0-9_\-\.]+$", RegexOptions.Compiled);

    // Null when acceptable, otherwise the message to show.
    public static string? CheckPassword(string? password)
        => (password ?? "").Length is >= MIN_PASSWORD_LENGTH and <= MAX_PASSWORD_LENGTH ? null
           : $"Password must be {MIN_PASSWORD_LENGTH} to {MAX_PASSWORD_LENGTH} characters.";

    // Null when acceptable, otherwise the message to show; the username is already trimmed.
    public static string? CheckUsername(string? username)
    {
        string name = username ?? "";
        if (name.Length < MIN_USERNAME_LENGTH || name.Length > MAX_USERNAME_LENGTH)
            return $"Username must be {MIN_USERNAME_LENGTH} to {MAX_USERNAME_LENGTH} characters.";
        if (!usernamePattern.IsMatch(name))
            return "Username may only contain letters, numbers, underscores, hyphens and dots.";
        return null;
    }
}
