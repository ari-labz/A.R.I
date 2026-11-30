using ARI.Common;

namespace ARI.LLM;

public static class ReasoningEffortStore
{
    // Three honest levels, as Qwen 3.8 exposes them.
    public static readonly string[] Levels = ["low", "medium", "xhigh"];

    // Hardcoded starting points, to be tuned.
    public static readonly double[] Multipliers = [1.0, 2.5, 5.0];

    private static readonly string filePath = Path.Combine(Paths.PersistentData, "reasoning-effort.txt");
    private static readonly object Lock = new();

    // Defaults to low.
    public static int Step
    {
        get
        {
            lock (Lock)
            {
                try
                {
                    if (File.Exists(filePath) && int.TryParse(File.ReadAllText(filePath).Trim(), out int s))
                        return Math.Clamp(s, 0, Levels.Length - 1);
                }
                catch { /* fall through to default */ }
                return 0;
            }
        }
        set
        {
            lock (Lock)
            {
                int s = Math.Clamp(value, 0, Levels.Length - 1);
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                File.WriteAllText(filePath, s.ToString());
            }
        }
    }

    public static string Level => Levels[Step];

    public static double Multiplier => Multipliers[Step];
}
