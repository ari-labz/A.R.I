namespace ARI.LLM;

internal abstract class FileTool : Tool
{
    protected readonly string root;
    protected readonly CancellationToken ct;

    protected FileTool(string root, CancellationToken ct)
    {
        this.root = root;
        this.ct   = ct;
    }

    protected string? Resolve(string relPath)
    {
        string absPath = Path.GetFullPath(Path.Combine(root, relPath));
        return absPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? absPath : null;
    }

    // History compaction hides earlier results behind these placeholders.
    protected static bool IsRedactionPlaceholder(string? s)
    {
        string t = (s ?? "").Trim();
        return t is "[content omitted]" or "[omitted]";
    }
}
