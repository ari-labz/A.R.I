using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ARI.API.Auth;

// The device-to-server encryption that sits on top of TLS. Each signed-in device has its own key from the SRP sign-in,
// so anything relaying the traffic (a tunnel, a proxy, the Wi-Fi) sees only ciphertext. The browser half is ARI.UI/public/e2ee.js.
//
// Sealed message: nonce(12) | AES-256-GCM ciphertext+tag(16). Additional data binds each message to its direction and place,
// so a sealed request can't be replayed as a response, onto another path, or into another stream position.
public static class E2ee
{
    public const string VERSION     = "ari-e2ee-v1";
    public const string HEADER      = "X-ARI-E2EE";
    public const string ENV_HEADER  = "X-ARI-E2EE-Env";
    public const string QUERY_PARAM = "_e2ee";
    private const int NONCE = 12, TAG = 16;

    // How old a request may be. Older ones, and anything sealed before this server started, are refused, so a captured request can't be replayed later.
    public static readonly TimeSpan MAX_AGE = TimeSpan.FromMinutes(2);
    // The process's own start: a field set to "now" is only filled in when first used, which is after the first request was sent, so that one was refused.
    public static readonly long StartedAtMs = new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime).ToUnixTimeMilliseconds();

    public sealed record Keys(byte[] ClientToServer, byte[] ServerToClient);

    private static readonly ConcurrentDictionary<string, Keys> keyCache = new();
    private static readonly ConcurrentDictionary<string, long> seenNonces = new();

    /// ##########################
    ///     Keys
    /// ##########################
    // One SRP key per device; two directional keys from it, so the two sides never seal with the same key and nonce.
    public static Keys Derive(byte[] srpKey, string sessionId)
    {
        byte[] salt = Encoding.UTF8.GetBytes(sessionId);
        return new Keys(
            HKDF.DeriveKey(HashAlgorithmName.SHA256, srpKey, 32, salt, Encoding.UTF8.GetBytes(VERSION + "|c2s")),
            HKDF.DeriveKey(HashAlgorithmName.SHA256, srpKey, 32, salt, Encoding.UTF8.GetBytes(VERSION + "|s2c")));
    }

    public static Keys For(UserSession session) =>
        keyCache.GetOrAdd(session.SessionId, _ => Derive(session.E2eeKey!, session.SessionId));

    public static void Forget(string sessionId) => keyCache.TryRemove(sessionId, out _);
    /// ##########################


    /// ##########################
    ///     Seal / open
    /// ##########################
    public static byte[] Seal(byte[] key, byte[] plaintext, string aad)
    {
        byte[] output = new byte[NONCE + plaintext.Length + TAG];
        Span<byte> nonce = output.AsSpan(0, NONCE);
        RandomNumberGenerator.Fill(nonce);
        using AesGcm aes = new(key, TAG);
        aes.Encrypt(nonce, plaintext, output.AsSpan(NONCE, plaintext.Length), output.AsSpan(NONCE + plaintext.Length, TAG), Encoding.UTF8.GetBytes(aad));
        return output;
    }

    public static byte[]? Open(byte[] key, byte[] sealedBytes, string aad)
    {
        if (sealedBytes.Length < NONCE + TAG)
            return null;
        int len = sealedBytes.Length - NONCE - TAG;
        byte[] plain = new byte[len];
        try
        {
            using AesGcm aes = new(key, TAG);
            aes.Decrypt(sealedBytes.AsSpan(0, NONCE), sealedBytes.AsSpan(NONCE, len), sealedBytes.AsSpan(NONCE + len, TAG), plain, Encoding.UTF8.GetBytes(aad));
            return plain;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static string NonceOf(byte[] sealedBytes) => Convert.ToBase64String(sealedBytes, 0, NONCE);
    /// ##########################


    /// ##########################
    ///     Additional data
    /// ##########################
    public static string RequestAad(string method, string path)        => $"{VERSION}|req|{method.ToUpperInvariant()}|{path}";
    public static string ResponseAad(string requestNonce)              => $"{VERSION}|res|{requestNonce}";
    public static string StreamAad(string requestNonce, long sequence) => $"{VERSION}|sse|{requestNonce}|{sequence}";
    public static string LoginAad(string challengeId)                  => $"{VERSION}|login|{challengeId}";
    public static string SocketAad(string openNonce, string direction, long sequence) => $"{VERSION}|ws|{openNonce}|{direction}|{sequence}";
    /// ##########################


    /// ##########################
    ///     Replay
    /// ##########################
    // True when the request is fresh and its nonce hasn't been seen; the nonce is then remembered until it would be too old anyway.
    public static bool Fresh(string sessionId, string nonce, long sentAtMs)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (sentAtMs < StartedAtMs || Math.Abs(now - sentAtMs) > MAX_AGE.TotalMilliseconds)
            return false;
        if (seenNonces.Count > 50_000)
            foreach (KeyValuePair<string, long> old in seenNonces)
                if (now - old.Value > MAX_AGE.TotalMilliseconds * 2)
                    seenNonces.TryRemove(old.Key, out _);
        return seenNonces.TryAdd(sessionId + "|" + nonce, now);
    }
    /// ##########################
}
