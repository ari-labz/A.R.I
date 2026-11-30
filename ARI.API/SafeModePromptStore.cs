using ARI.Common;

namespace ARI.API;

public static class SafeModePromptStore
{
    private const string DEFAULT = "Please help me plan this change, but do not edit any files — use read-only operations only, then present a plan.";
    private static readonly string filePath = Path.Combine(Paths.PersistentData, "safemode_prompt.txt");
    private static readonly object Lock = new();

    public static string Get()
    {
        lock (Lock)
        {
            try { return File.Exists(filePath) ? File.ReadAllText(filePath).Trim() : DEFAULT; }
            catch { return DEFAULT; }
        }
    }

    public static void Set(string? text)
    {
        lock (Lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.WriteAllText(filePath, text?.Trim() ?? "");
        }
    }
}
