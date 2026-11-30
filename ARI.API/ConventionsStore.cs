using ARI.Common;

namespace ARI.API;

// Read by the Code agent at the start of every Code thread.
public static class ConventionsStore
{
    private static readonly string filePath = Path.Combine(Paths.PersistentData, "coding_conventions.md");
    private static readonly object Lock = new();

    public static string Get()
    {
        lock (Lock)
        {
            try { return File.Exists(filePath) ? File.ReadAllText(filePath) : ""; }
            catch { return ""; }
        }
    }

    public static void Set(string? text)
    {
        lock (Lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.WriteAllText(filePath, text ?? "");
        }
    }
}
