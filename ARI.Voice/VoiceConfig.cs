namespace ARI.Voice;

public class VoiceConfig
{
    public bool Enabled { get; init; }
    public string DefaultEngine { get; init; } = "StyleTTS2";
    // 0 keeps the engine loaded from startup; otherwise it starts on first use and stops after this many idle minutes.
    public int IdleStopMinutes { get; init; } = 10;
    // An empty name picks the first model found.
    public Dictionary<string, string> DefaultModels { get; init; } = new();
}
