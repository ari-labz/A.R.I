namespace ARI.LLM;

// Every note write is committed, so it can be undone.
internal static class BrainGit
{
    // Scoped to exactly the files this call touched.
    internal static string Commit(string vaultRoot, string message, params string[] relativePaths)
    {
        (int _, string status, string _) = AriGit.Run(vaultRoot, ["status", "--porcelain"]);
        if (string.IsNullOrWhiteSpace(status))
            return "(No git changes detected.)";

        foreach (string path in relativePaths)
            AriGit.Run(vaultRoot, ["add", "--", path]);
        (int code, string _, string err) = AriGit.Commit(vaultRoot, message);
        if (code != 0)
            return $"Commit failed: {err}";

        (int _, string head, string _) = AriGit.Run(vaultRoot, ["log", "-1", "--format=%h %s"]);
        return $"Committed to brain: {head}";
    }
}
