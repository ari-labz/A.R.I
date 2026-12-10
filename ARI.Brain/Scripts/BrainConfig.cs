using System.Text.Json.Serialization;

namespace ARI.BrainVault;

// The names are pinned so a camelCase serializer elsewhere can't rename the keys in AriConfig.json.
public class BrainConfig
{
    public bool Enabled { get; init; }

    // Empty expands to ~/.ari/Brain at startup.
    [JsonPropertyName("VaultPath")]
    public string VaultPath { get; set; } = string.Empty;

    [JsonPropertyName("BackupPath")]
    public string BackupPath { get; set; } = "./Backups";

    [JsonPropertyName("MaxBackups")]
    public int MaxBackups { get; set; } = 5;

    // Finds notes by meaning as well as by keyword, using a small embedding model ARI downloads and runs.
    [JsonPropertyName("MeaningSearch")]
    public bool MeaningSearch { get; set; } = true;
}
