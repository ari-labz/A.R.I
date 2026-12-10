using System.Collections.Concurrent;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using ARI.Common;

namespace ARI.API.Auth;

// The server half of an SRP sign-in waiting for the client's proof. Each challenge is used once and lasts a minute.
public static class SrpChallenges
{
    private static readonly TimeSpan LIFETIME = TimeSpan.FromMinutes(1);

    private sealed record Pending(int? UserId, BigInteger V, BigInteger B, BigInteger Bpub, DateTimeOffset Expires);

    private static readonly ConcurrentDictionary<string, Pending> pending = new();
    private static readonly Lazy<byte[]> fakeSaltKey = new(LoadOrCreateFakeSaltKey);

    public sealed record Start(string ChallengeId, string Salt, string B);

    // An unknown username gets a believable salt and challenge too, so the answer doesn't reveal which accounts exist.
    public static Start Begin(User? user, string username)
    {
        Sweep();
        Srp srp = Srp.Default;
        string saltHex;
        BigInteger v;
        if (user is { UsesSrp: true })
        {
            saltHex = user.SrpSalt;
            v       = Srp.FromHex(user.SrpVerifier);
        }
        else
        {
            byte[] fake = HMACSHA256.HashData(fakeSaltKey.Value, Encoding.UTF8.GetBytes(username.ToLowerInvariant()));
            saltHex = Convert.ToHexString(fake, 0, 16).ToLowerInvariant();
            v       = srp.Verifier(Srp.FromBytes(RandomNumberGenerator.GetBytes(32)));
        }

        (BigInteger b, BigInteger B) = srp.ServerEphemeral(v);
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        pending[id] = new Pending(user is { UsesSrp: true } ? user.Id : null, v, b, B, DateTimeOffset.UtcNow + LIFETIME);
        return new Start(id, saltHex, Srp.ToHex(B));
    }

    // The shared key when the proof is right for a real account, else null. The challenge is spent either way.
    public static (int userId, byte[] key, byte[] serverProof)? Finish(string challengeId, string aHex, string clientProofHex)
    {
        if (!pending.TryRemove(challengeId ?? "", out Pending? p) || p.Expires < DateTimeOffset.UtcNow)
            return null;
        BigInteger A;
        byte[] proof;
        try
        {
            A     = Srp.FromHex(aHex);
            proof = Convert.FromHexString(clientProofHex);
        }
        catch (FormatException)
        {
            return null;
        }
        byte[]? key = Srp.Default.ServerSession(p.V, p.B, p.Bpub, A, proof, out byte[] serverProof);
        if (key is null || p.UserId is null)
            return null;
        return (p.UserId.Value, key, serverProof);
    }

    // A salt and verifier sent by a client: hex, a sane salt length, and a verifier inside the group.
    public static bool ValidVerifier(string? saltHex, string? verifierHex)
    {
        if (string.IsNullOrEmpty(saltHex) || string.IsNullOrEmpty(verifierHex))
            return false;
        try
        {
            int saltLen = Convert.FromHexString(saltHex).Length;
            BigInteger v = Srp.FromHex(verifierHex);
            return saltLen is >= 16 and <= 64 && v > 1 && v < Srp.Default.N;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void Sweep()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, Pending> kv in pending)
            if (kv.Value.Expires < now)
                pending.TryRemove(kv.Key, out _);
    }

    private static byte[] LoadOrCreateFakeSaltKey()
    {
        string path = Path.Combine(Paths.Keys, "srp-decoy-key.bin");
        if (File.Exists(path))
            return File.ReadAllBytes(path);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Paths.Keys);
        File.WriteAllBytes(path, key);
        return key;
    }
}
