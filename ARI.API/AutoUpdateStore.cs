using ARI.Common;
using System.Text.Json;

namespace ARI.API;

// Off by default.
public static class AutoUpdateStore
{
    public sealed class State
    {
        public bool Enabled { get; set; }
        public string? LastResult  { get; set; }   // "Handed 0.9.8 → 0.9.9 to the Installer", "No Installer found", …
        public DateTime? LastAt { get; set; }
        public string? PendingFrom { get; set; }   // the version that shut down to update; cleared on the next start
    }

    private static readonly SemaphoreSlim wake = new(0, 1);

    public static volatile bool Busy;

    // False when a check is already waiting.
    public static bool RequestCheck()
    {
        try
        {
            wake.Release();
            return true;
        }
        catch (SemaphoreFullException) { return false; }
    }

    public static Task WaitForNextCheck(TimeSpan max, CancellationToken ct) => wake.WaitAsync(max, ct);

    private static readonly string filePath = Path.Combine(Paths.PersistentData, "AutoUpdate.json");
    private static readonly object Lock = new();
    private static readonly JsonSerializerOptions json = new() { WriteIndented = true };

    public static State Get()
    {
        lock (Lock)
        {
            try { return File.Exists(filePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(filePath)) ?? new() : new(); }
            catch { return new(); }
        }
    }

    public static State Update(Action<State> change)
    {
        lock (Lock)
        {
            State s = Get();
            change(s);
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.WriteAllText(filePath, JsonSerializer.Serialize(s, json));
            return s;
        }
    }
}
