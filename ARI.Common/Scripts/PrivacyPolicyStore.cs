namespace ARI.Common;

public static class PrivacyPolicyStore
{
    private static readonly string policyFile = Path.Combine(Paths.PersistentData, "PrivacyPolicy.md");
    private static readonly object fileLock = new();

    public static string Get()
    {
        lock (fileLock)
        {
            try { return File.Exists(policyFile) ? File.ReadAllText(policyFile) : ""; }
            catch { return ""; }
        }
    }
}
