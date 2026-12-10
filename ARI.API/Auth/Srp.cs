using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace ARI.API.Auth;

// SRP-6a (RFC 2945 / RFC 5054): the password proves itself without ever crossing the wire, and both sides end up with the same secret key.
// The server keeps only a verifier (v = g^x mod N), which can't be used to sign in and is slow to guess from, because x comes from PBKDF2.
// The browser half lives in ARI.UI/public/e2ee.js and must match this file exactly.
public sealed class Srp
{
    // RFC 5054 3072-bit group, generator 5.
    private const string N_3072 =
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
        "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
        "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
        "15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
        "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
        "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF";

    public static readonly Srp Default = new(N_3072, 5, SHA256.HashData);

    // The password is stretched before SRP sees it, so a stolen verifier costs this many hashes per guess.
    public const int PBKDF2_ITERATIONS = 600_000;
    public const string IDENTITY = "ari";

    public readonly BigInteger N;
    public readonly BigInteger G;
    public readonly int Length;
    private readonly Func<byte[], byte[]> hash;
    public readonly BigInteger K;

    public Srp(string nHex, int g, Func<byte[], byte[]> hash)
    {
        N      = FromHex(nHex);
        G      = g;
        Length = (nHex.Length + 1) / 2;
        this.hash = hash;
        K      = FromBytes(H(Pad(N), Pad(G)));
    }

    /// ##########################
    ///     Shared maths
    /// ##########################
    public byte[] H(params byte[][] parts)
    {
        using MemoryStream ms = new();
        foreach (byte[] p in parts)
            ms.Write(p);
        return hash(ms.ToArray());
    }

    public byte[] Pad(BigInteger n)
    {
        byte[] raw = ToBytes(n);
        if (raw.Length >= Length)
            return raw;
        byte[] padded = new byte[Length];
        Buffer.BlockCopy(raw, 0, padded, Length - raw.Length, raw.Length);
        return padded;
    }

    // x = H(s | H(I ":" P)) as in RFC 5054; P here is the PBKDF2-stretched password, never the raw one.
    public BigInteger X(byte[] salt, string identity, string stretchedPassword)
    {
        byte[] inner = H(Encoding.UTF8.GetBytes(identity + ":" + stretchedPassword));
        return FromBytes(H(salt, inner));
    }

    public BigInteger Verifier(BigInteger x) => BigInteger.ModPow(G, x, N);

    public BigInteger U(BigInteger a, BigInteger b) => FromBytes(H(Pad(a), Pad(b)));

    // The stretch both sides agree on. The salt doubles as the PBKDF2 salt.
    public static string Stretch(string password, byte[] salt)
    {
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, PBKDF2_ITERATIONS, HashAlgorithmName.SHA256, 32);
        return Convert.ToHexString(key).ToLowerInvariant();
    }

    // Used where the server itself makes a password (a temporary admin password) and must store only its verifier.
    public (byte[] salt, BigInteger verifier) MakeVerifier(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        return (salt, Verifier(X(salt, IDENTITY, Stretch(password, salt))));
    }
    /// ##########################


    /// ##########################
    ///     Server side
    /// ##########################
    public (BigInteger b, BigInteger B) ServerEphemeral(BigInteger v)
    {
        while (true)
        {
            BigInteger b = FromBytes(RandomNumberGenerator.GetBytes(32));
            BigInteger B = (K * v + BigInteger.ModPow(G, b, N)) % N;
            if (!B.IsZero)
                return (b, B);
        }
    }

    // Returns the shared key, or null when the client's proof is wrong (wrong password, or a tampered exchange).
    public byte[]? ServerSession(BigInteger v, BigInteger b, BigInteger B, BigInteger A, byte[] clientProof, out byte[] serverProof)
    {
        serverProof = [];
        // A ≡ 0 would let anyone compute S = 0 without the password.
        if ((A % N).IsZero)
            return null;
        BigInteger u = U(A, B);
        if (u.IsZero)
            return null;

        BigInteger S   = BigInteger.ModPow(A * BigInteger.ModPow(v, u, N) % N, b, N);
        byte[]     key = H(Pad(S));
        byte[]     m1  = H(Pad(A), Pad(B), key);
        if (!CryptographicOperations.FixedTimeEquals(m1, clientProof))
            return null;

        serverProof = H(Pad(A), m1, key);
        return key;
    }
    /// ##########################


    /// ##########################
    ///     Client side (used by tests and by server-made temporary passwords)
    /// ##########################
    public (byte[] key, byte[] m1, byte[] m2) ClientSession(BigInteger x, BigInteger a, BigInteger A, BigInteger B)
    {
        BigInteger u  = U(A, B);
        BigInteger gx = BigInteger.ModPow(G, x, N);
        BigInteger bs = ((B - K * gx) % N + N) % N;
        BigInteger S  = BigInteger.ModPow(bs, a + u * x, N);
        byte[] key = H(Pad(S));
        byte[] m1  = H(Pad(A), Pad(B), key);
        byte[] m2  = H(Pad(A), m1, key);
        return (key, m1, m2);
    }
    /// ##########################


    /// ##########################
    ///     Encoding (big-endian, unsigned)
    /// ##########################
    public static BigInteger FromHex(string hex) => FromBytes(Convert.FromHexString(hex.Replace(" ", "")));
    public static BigInteger FromBytes(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);
    public static byte[] ToBytes(BigInteger n) => n.ToByteArray(isUnsigned: true, isBigEndian: true);
    public static string ToHex(BigInteger n) => Convert.ToHexString(ToBytes(n)).ToLowerInvariant();
    /// ##########################
}
