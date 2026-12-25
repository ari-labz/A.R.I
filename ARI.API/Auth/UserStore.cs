using ARI.Common;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ARI.API.Auth;

// Never exposed to the network: only ARI touches users.db.
public class UserStore
{
    private const int FAILED_ATTEMPTS_BLOCK_THRESHOLD = 3;

    private readonly string connStr;
    private readonly ILogger<UserStore> log;

    public UserStore(ILogger<UserStore> log)
    {
        this.log = log;
        connStr  = $"Data Source={Paths.UsersDb}";
        // Before InitSchema creates the empty file, so an existing install can be told apart.
        Setup.SetupState.Init(log);
        InitSchema();
        // A fresh install has no account until someone claims it with the logged setup token.
        if (CountUsers() == 0)
            Setup.SetupState.AnnounceToken(log);
        LogPendingAdminPassword();
        ResolveMaster();
    }

    // An install that predates the setup wizard has no master user recorded, so its first admin becomes it.
    private void ResolveMaster()
    {
        if (Setup.SetupState.MasterUserId is null)
        {
            User? first = GetAll().FirstOrDefault(u => u.Role == Role.Admin);
            if (first is null)
                return;
            Setup.SetupState.SetMaster(first.Id);
            log.LogInformation("[Setup] Existing install: '{User}' is the master user account.", first.Username);
        }
        else
            Shared.MasterUserId = Setup.SetupState.MasterUserId.Value.ToString();
    }

    /// ##########################
    ///     Schema
    /// ##########################
    private void InitSchema()
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Users (
                Id                 INTEGER PRIMARY KEY AUTOINCREMENT,
                Username           TEXT    NOT NULL UNIQUE COLLATE NOCASE,
                PasswordHash       TEXT    NOT NULL,
                Role               TEXT    NOT NULL DEFAULT 'Guest',
                DisplayName        TEXT    NOT NULL DEFAULT '',
                MustChangePassword INTEGER NOT NULL DEFAULT 1,
                CreatedAt          INTEGER NOT NULL,
                LastActiveAt       INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS Sessions (
                SessionId  TEXT    PRIMARY KEY,
                UserId     INTEGER NOT NULL,
                ExpiresAt  INTEGER NOT NULL,
                DeviceHint TEXT    NOT NULL DEFAULT '',
                IsDesktop  INTEGER NOT NULL DEFAULT 0,
                LastUsedAt INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS PersonalTokens (
                Id         TEXT    PRIMARY KEY,
                UserId     INTEGER NOT NULL,
                Name       TEXT    NOT NULL,
                TokenHash  TEXT    NOT NULL UNIQUE,
                Prefix     TEXT    NOT NULL,
                CreatedAt  INTEGER NOT NULL,
                LastUsedAt INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS IpBlocklist (
                Ip             TEXT PRIMARY KEY,
                BlockedAt      INTEGER NOT NULL,
                FailedAttempts INTEGER NOT NULL DEFAULT 0
            );
            """;
        cmd.ExecuteNonQuery();

        AddColumnIfMissing(conn, "Users",    "SrpSalt",     "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing(conn, "Users",    "SrpVerifier", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing(conn, "Sessions", "E2eeKey",     "BLOB");

        // Every session must have a device key, so any made before encrypted sign-in is signed out at startup.
        using SqliteCommand purge = conn.CreateCommand();
        purge.CommandText = "DELETE FROM Sessions WHERE E2eeKey IS NULL";
        purge.ExecuteNonQuery();
    }

    private static void AddColumnIfMissing(SqliteConnection conn, string table, string column, string type)
    {
        using SqliteCommand check = conn.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $c";
        check.Parameters.AddWithValue("$c", column);
        if (Convert.ToInt32(check.ExecuteScalar()) > 0)
            return;
        using SqliteCommand alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
        alter.ExecuteNonQuery();
    }

    // Runs on every boot, so a missed log line is never fatal.
    private void LogPendingAdminPassword()
    {
        User? admin = GetByUsername("admin");
        if (admin is null || !admin.MustChangePassword)
            return;

        string password = AuthService.GenerateRandomPassword(12);
        (byte[] salt, System.Numerics.BigInteger verifier) = Srp.Default.MakeVerifier(password);
        SetVerifier(admin.Id, Convert.ToHexString(salt).ToLowerInvariant(), Srp.ToHex(verifier), mustChange: true);

        log.LogWarning("Admin password has not been changed. Temporary password: {Password}", password);
    }

    public int CountUsers()
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Users";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    /// ##########################


    /// ##########################
    ///     Users
    /// ##########################
    public User? GetByUsername(string username)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Users WHERE Username = $u COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$u", username);
        using SqliteDataReader r = cmd.ExecuteReader();
        return r.Read() ? ReadUser(r) : null;
    }

    public User? GetById(int id)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Users WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using SqliteDataReader r = cmd.ExecuteReader();
        return r.Read() ? ReadUser(r) : null;
    }

    public List<User> GetAll()
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Users ORDER BY CreatedAt";
        using SqliteDataReader r = cmd.ExecuteReader();
        List<User> list = new List<User>();
        while (r.Read())
            list.Add(ReadUser(r));
        return list;
    }

    public User CreateUser(string username, string passwordHash, Role role, string displayName)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Users (Username, PasswordHash, Role, DisplayName, MustChangePassword, CreatedAt)
            VALUES ($u, $ph, $role, $dn, 1, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$u",    username);
        cmd.Parameters.AddWithValue("$ph",   passwordHash);
        cmd.Parameters.AddWithValue("$role", role.ToString());
        cmd.Parameters.AddWithValue("$dn",   displayName);
        cmd.Parameters.AddWithValue("$now",  now);
        int id = Convert.ToInt32(cmd.ExecuteScalar());
        return GetById(id)!;
    }

    public void SetPassword(int userId, string passwordHash, bool mustChange)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET PasswordHash = $ph, MustChangePassword = $mc WHERE Id = $id";
        cmd.Parameters.AddWithValue("$ph", passwordHash);
        cmd.Parameters.AddWithValue("$mc", mustChange ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    }

    // For the rare place a plain password still reaches the server (an older client): it is turned into a verifier at once and never stored.
    public void SetPasswordAsVerifier(int userId, string password, bool mustChange)
    {
        (byte[] salt, System.Numerics.BigInteger verifier) = Srp.Default.MakeVerifier(password);
        SetVerifier(userId, Convert.ToHexString(salt).ToLowerInvariant(), Srp.ToHex(verifier), mustChange);
    }

    // Only the SRP salt and verifier are kept; the old bcrypt hash is wiped so a password can never be checked the old way again.
    public void SetVerifier(int userId, string saltHex, string verifierHex, bool mustChange)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET SrpSalt = $s, SrpVerifier = $v, PasswordHash = '', MustChangePassword = $mc WHERE Id = $id";
        cmd.Parameters.AddWithValue("$s",  saltHex);
        cmd.Parameters.AddWithValue("$v",  verifierHex);
        cmd.Parameters.AddWithValue("$mc", mustChange ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    }

    public void SetDisplayName(int userId, string name)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET DisplayName = $dn WHERE Id = $id";
        cmd.Parameters.AddWithValue("$dn", name);
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    }

    // Returns false if the new username is already taken.
    public bool SetUsername(int userId, string newUsername)
    {
        if (GetByUsername(newUsername) is { } existing && existing.Id != userId)
            return false;
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET Username = $u WHERE Id = $id";
        cmd.Parameters.AddWithValue("$u",   newUsername);
        cmd.Parameters.AddWithValue("$id",  userId);
        cmd.ExecuteNonQuery();
        return true;
    }

    public void TouchLastActive(int userId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET LastActiveAt = $now WHERE Id = $id";
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$id",  userId);
        cmd.ExecuteNonQuery();
    }

    public void DeleteUser(int userId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Users WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    }
    /// ##########################


    /// ##########################
    ///     Personal access tokens
    /// ##########################
    public const int MAX_TOKENS_PER_USER = 50;

    public int CountTokens(int userId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM PersonalTokens WHERE UserId = $u";
        cmd.Parameters.AddWithValue("$u", userId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public PersonalToken CreateToken(int userId, string name, string tokenHash, string prefix)
    {
        PersonalToken t = new() { Id = Guid.NewGuid().ToString("N"), UserId = userId, Name = name, Prefix = prefix, CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO PersonalTokens (Id, UserId, Name, TokenHash, Prefix, CreatedAt) VALUES ($id, $u, $n, $h, $p, $c)";
        cmd.Parameters.AddWithValue("$id", t.Id);
        cmd.Parameters.AddWithValue("$u", userId);
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$h", tokenHash);
        cmd.Parameters.AddWithValue("$p", prefix);
        cmd.Parameters.AddWithValue("$c", t.CreatedAt);
        cmd.ExecuteNonQuery();
        return t;
    }

    public PersonalToken? GetToken(string id)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM PersonalTokens WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using SqliteDataReader r = cmd.ExecuteReader();
        return r.Read() ? ReadToken(r) : null;
    }

    public PersonalToken? FindTokenByHash(string tokenHash)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM PersonalTokens WHERE TokenHash = $h";
        cmd.Parameters.AddWithValue("$h", tokenHash);
        using SqliteDataReader r = cmd.ExecuteReader();
        return r.Read() ? ReadToken(r) : null;
    }

    public List<PersonalToken> ListTokens(int? userId = null)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = userId is null ? "SELECT * FROM PersonalTokens ORDER BY CreatedAt DESC" : "SELECT * FROM PersonalTokens WHERE UserId = $u ORDER BY CreatedAt DESC";
        if (userId is not null)
            cmd.Parameters.AddWithValue("$u", userId);
        using SqliteDataReader r = cmd.ExecuteReader();
        List<PersonalToken> list = new();
        while (r.Read())
            list.Add(ReadToken(r));
        return list;
    }

    public bool RevokeToken(string id, int? userId = null)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = userId is null ? "DELETE FROM PersonalTokens WHERE Id = $id" : "DELETE FROM PersonalTokens WHERE Id = $id AND UserId = $u";
        cmd.Parameters.AddWithValue("$id", id);
        if (userId is not null)
            cmd.Parameters.AddWithValue("$u", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    // At most once a minute, so busy clients don't write constantly.
    public void TouchToken(string id, long lastUsedAt)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now - lastUsedAt < 60)
            return;
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE PersonalTokens SET LastUsedAt = $t WHERE Id = $id";
        cmd.Parameters.AddWithValue("$t", now);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private static PersonalToken ReadToken(SqliteDataReader r) => new()
    {
        Id         = r.GetString(r.GetOrdinal("Id")),
        UserId     = r.GetInt32(r.GetOrdinal("UserId")),
        Name       = r.GetString(r.GetOrdinal("Name")),
        Prefix     = r.GetString(r.GetOrdinal("Prefix")),
        CreatedAt  = r.GetInt64(r.GetOrdinal("CreatedAt")),
        LastUsedAt = r.GetInt64(r.GetOrdinal("LastUsedAt")),
    };
    /// ##########################


    /// ##########################
    ///     Sessions
    /// ##########################
    public void CreateSession(UserSession session)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Sessions (SessionId, UserId, ExpiresAt, DeviceHint, IsDesktop, LastUsedAt, E2eeKey)
            VALUES ($sid, $uid, $exp, $dh, $id, $lu, $key)
            """;
        cmd.Parameters.AddWithValue("$key", (object?)session.E2eeKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sid", session.SessionId);
        cmd.Parameters.AddWithValue("$uid", session.UserId);
        cmd.Parameters.AddWithValue("$exp", session.ExpiresAt);
        cmd.Parameters.AddWithValue("$dh",  session.DeviceHint);
        cmd.Parameters.AddWithValue("$id",  session.IsDesktop ? 1 : 0);
        cmd.Parameters.AddWithValue("$lu",  session.LastUsedAt);
        cmd.ExecuteNonQuery();
    }

    public UserSession? GetSession(string sessionId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Sessions WHERE SessionId = $sid";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using SqliteDataReader r = cmd.ExecuteReader();
        return r.Read() ? ReadSession(r) : null;
    }

    public List<UserSession> GetSessionsForUser(int userId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Sessions WHERE UserId = $uid AND ExpiresAt > $now ORDER BY LastUsedAt DESC";
        cmd.Parameters.AddWithValue("$uid", userId);
        cmd.Parameters.AddWithValue("$now", now);
        using SqliteDataReader r = cmd.ExecuteReader();
        List<UserSession> list = new List<UserSession>();
        while (r.Read())
            list.Add(ReadSession(r));
        return list;
    }

    public List<UserSession> GetAllActiveSessions()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Sessions WHERE ExpiresAt > $now ORDER BY LastUsedAt DESC";
        cmd.Parameters.AddWithValue("$now", now);
        using SqliteDataReader r = cmd.ExecuteReader();
        List<UserSession> list = new List<UserSession>();
        while (r.Read())
            list.Add(ReadSession(r));
        return list;
    }

    public void RevokeSession(string sessionId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Sessions WHERE SessionId = $sid";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
    }

    public void RevokeAllSessionsForUser(int userId)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Sessions WHERE UserId = $uid";
        cmd.Parameters.AddWithValue("$uid", userId);
        cmd.ExecuteNonQuery();
    }

    public void TouchSession(string sessionId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Sessions SET LastUsedAt = $now WHERE SessionId = $sid";
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
    }
    /// ##########################


    /// ##########################
    ///     IP Blocklist
    /// ##########################
    private const int BLOCK_MINUTES = 15;

    public bool IsBlocked(string ip)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        // A block lasts from the last failed attempt; an admin can lift it sooner.
        cmd.CommandText = $"SELECT COUNT(*) FROM IpBlocklist WHERE Ip = $ip AND FailedAttempts >= {FAILED_ATTEMPTS_BLOCK_THRESHOLD} AND BlockedAt > $since";
        cmd.Parameters.AddWithValue("$ip", ip);
        cmd.Parameters.AddWithValue("$since", DateTimeOffset.UtcNow.ToUnixTimeSeconds() - BLOCK_MINUTES * 60);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    // Callers notify the owner once an address is blocked.
    public int RecordFailedAttempt(string ip)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO IpBlocklist (Ip, BlockedAt, FailedAttempts)
            VALUES ($ip, $now, 1)
            ON CONFLICT(Ip) DO UPDATE SET
                FailedAttempts = CASE WHEN BlockedAt < $now - $window THEN 1 ELSE FailedAttempts + 1 END,
                BlockedAt      = $now
            """;
        cmd.Parameters.AddWithValue("$ip",  ip);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$window", BLOCK_MINUTES * 60);
        cmd.ExecuteNonQuery();

        using SqliteCommand readCmd = conn.CreateCommand();
        readCmd.CommandText = "SELECT FailedAttempts FROM IpBlocklist WHERE Ip = $ip";
        readCmd.Parameters.AddWithValue("$ip", ip);
        return Convert.ToInt32(readCmd.ExecuteScalar());
    }

    public void ClearFailedAttempts(string ip)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM IpBlocklist WHERE Ip = $ip";
        cmd.Parameters.AddWithValue("$ip", ip);
        cmd.ExecuteNonQuery();
    }

    public List<BlockedIp> GetBlockedIps()
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM IpBlocklist WHERE FailedAttempts >= {FAILED_ATTEMPTS_BLOCK_THRESHOLD} ORDER BY BlockedAt DESC";
        using SqliteDataReader r = cmd.ExecuteReader();
        List<BlockedIp> list = new List<BlockedIp>();
        while (r.Read())
            list.Add(new BlockedIp
            {
                Ip             = r.GetString(0),
                BlockedAt      = r.GetInt64(1),
                FailedAttempts = r.GetInt32(2),
            });
        return list;
    }

    public bool UnblockIp(string ip)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM IpBlocklist WHERE Ip = $ip";
        cmd.Parameters.AddWithValue("$ip", ip);
        return cmd.ExecuteNonQuery() > 0;
    }
    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    private SqliteConnection Open()
    {
        SqliteConnection conn = new SqliteConnection(connStr);
        conn.Open();
        conn.CreateCommand().ExecuteNonQuery();
        using SqliteCommand pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static User ReadUser(SqliteDataReader r) => new()
    {
        Id                 = r.GetInt32(r.GetOrdinal("Id")),
        Username           = r.GetString(r.GetOrdinal("Username")),
        PasswordHash       = r.GetString(r.GetOrdinal("PasswordHash")),
        Role               = Enum.Parse<Role>(r.GetString(r.GetOrdinal("Role"))),
        DisplayName        = r.GetString(r.GetOrdinal("DisplayName")),
        MustChangePassword = r.GetInt32(r.GetOrdinal("MustChangePassword")) == 1,
        SrpSalt            = r.GetString(r.GetOrdinal("SrpSalt")),
        SrpVerifier        = r.GetString(r.GetOrdinal("SrpVerifier")),
        CreatedAt          = r.GetInt64(r.GetOrdinal("CreatedAt")),
        LastActiveAt       = r.GetInt64(r.GetOrdinal("LastActiveAt")),
    };

    private static UserSession ReadSession(SqliteDataReader r) => new()
    {
        SessionId  = r.GetString(r.GetOrdinal("SessionId")),
        UserId     = r.GetInt32(r.GetOrdinal("UserId")),
        ExpiresAt  = r.GetInt64(r.GetOrdinal("ExpiresAt")),
        DeviceHint = r.GetString(r.GetOrdinal("DeviceHint")),
        IsDesktop  = r.GetInt32(r.GetOrdinal("IsDesktop")) == 1,
        LastUsedAt = r.GetInt64(r.GetOrdinal("LastUsedAt")),
        E2eeKey    = r.IsDBNull(r.GetOrdinal("E2eeKey")) ? null : (byte[])r["E2eeKey"],
    };
    /// ##########################
}
