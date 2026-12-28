using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ARI.Core;

// Proves a download is the one the maintainer signed. The private key never goes to GitHub, so someone who gets into the
// account there still can't publish an update that installs itself. See Documentation/Installer/Auto-Update.md.
internal static class ReleaseCheck
{
    public const string SUMS = "SHA256SUMS";
    public const string SIGNATURE = "SHA256SUMS.sig";
    private const string KEY_RESOURCE = "ARI.Core.release-key.pub.pem";

    // Holds one public key, or two while moving from an old key to a new one.
    internal static string TrustedKeys()
    {
        using Stream? file = Assembly.GetExecutingAssembly().GetManifestResourceStream(KEY_RESOURCE);
        return file is null ? "" : new StreamReader(file).ReadToEnd();
    }

    /// <summary>The signed SHA-256 of a release file. Throws if the list isn't signed by a trusted key or doesn't name the file.
    /// File names carry the version, so an old signed list can't pass off an old build as a new one.</summary>
    internal static string SignedHash(byte[] sums, byte[] signature, string fileName, string keys)
    {
        MatchCollection trusted = Regex.Matches(keys, "-----BEGIN PUBLIC KEY-----.+?-----END PUBLIC KEY-----", RegexOptions.Singleline);
        if (trusted.Count == 0)
            throw new InvalidOperationException("This build has no release key, so it can't check an update. Update it by hand.");
        if (!trusted.Any(key => IsSignedBy(key.Value, sums, signature)))
            throw new InvalidOperationException("The update isn't signed with ARI's release key, so it was not installed.");

        foreach (string line in Encoding.UTF8.GetString(sums).Split('\n'))
        {
            Match entry = Regex.Match(line.TrimEnd('\r'), @"^([0-9a-fA-F]{64}) [ *](.+)$");
            if (entry.Success && entry.Groups[2].Value == fileName)
                return entry.Groups[1].Value;
        }
        throw new InvalidOperationException($"The signed list of files doesn't include {fileName}, so it was not installed.");
    }

    internal static async Task CheckFile(string path, string expectedHash, CancellationToken stop)
    {
        await using FileStream file = File.OpenRead(path);
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(file, stop));
        if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The download doesn't match its signed fingerprint, so it was not installed.");
    }

    private static bool IsSignedBy(string key, byte[] data, byte[] signature)
    {
        using ECDsa ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(key);
        try { return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence); }
        catch (CryptographicException) { return false; }
    }
}
