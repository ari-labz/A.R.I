namespace ARI.VoiceSynthesis;

public class VoiceSynthesisConfig
{
    public bool Enabled { get; init; }
    public string StyleTtsPath { get; set; } = "";
    public string VoicesPath   { get; set; } = "";

    // Mutable state never lives under StyleTtsPath, which is install content an update may replace.
    public string DataDir { get; set; } = "";
}
