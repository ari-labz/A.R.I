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

    // Per-server overrides, by server name, in reasoning-effort-servers.json ({"Main Server": "xhigh"}).
    // Servers differ in speed: the fast 35B can afford to think longer than the 27B, and thinking longer is what
    // makes it check memory and tools instead of filling gaps with plausible guesses. Unlisted servers use Step.
    private static readonly string serversPath = Path.Combine(Paths.PersistentData, "reasoning-effort-servers.json");

    public static int StepFor(string? serverName)
    {
        if (string.IsNullOrEmpty(serverName))
            return Step;
        lock (Lock)
        {
            try
            {
                if (File.Exists(serversPath)
                    && System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(serversPath)) is { } map
                    && map.FirstOrDefault(kv => kv.Key.Equals(serverName, StringComparison.OrdinalIgnoreCase)).Value is { } level
                    && Array.IndexOf(Levels, level.Trim().ToLowerInvariant()) is >= 0 and var i)
                    return i;
            }
            catch { /* a bad file falls back to the global level */ }
        }
        return Step;
    }

    public static string LevelFor(string? serverName) => Levels[StepFor(serverName)];

    public static double MultiplierFor(string? serverName) => Multipliers[StepFor(serverName)];
}
