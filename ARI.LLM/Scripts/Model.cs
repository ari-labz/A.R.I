using System.Text.Json.Serialization;
using ARI.Common;

namespace ARI.LLM;

public class Model
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    // Includes the subdirectory.
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    // Only set for multimodal models.
    [JsonPropertyName("mmprojPath")]
    public string MmprojPath { get; set; } = "";

    [JsonPropertyName("downloadLink")]
    public string DownloadLink { get; set; } = "";

    [JsonPropertyName("mmprojDownloadLink")]
    public string MmprojDownloadLink { get; set; } = "";

    // Sampler settings live on Server, so they follow the hardware.

    [JsonPropertyName("jinja")]
    public bool Jinja { get; set; } = true;

    [JsonPropertyName("chatTemplatePath")]
    public string? ChatTemplatePath { get; set; }

    [JsonPropertyName("modelSize")]
    public string ModelSize { get; set; } = "";

    [JsonPropertyName("moe")]
    public bool MoE { get; set; }

    [JsonPropertyName("mtp")]
    public bool MTP { get; set; }

    [JsonPropertyName("supportsThinking")]
    public bool SupportsThinking { get; set; }

    // Auto-detected from the chat template, not user-set.
    [JsonIgnore]
    public bool SupportsReasoningEffort { get; set; }

    [JsonIgnore]
    public bool Downloaded { get; set; }

    [JsonIgnore]
    public long FileSizeBytes { get; set; }

    [JsonIgnore]
    public GgufReader.KvArchParams? KvArch { get; set; }

    public void RefreshDownloadedState(string modelsPath)
    {
        string fullPath = System.IO.Path.Combine(modelsPath, Path);
        Downloaded = File.Exists(fullPath);
        if (Downloaded)
        {
            FileSizeBytes = new FileInfo(fullPath).Length;
            KvArch = GgufReader.TryRead(fullPath);
            string? tmplPath = ChatTemplatePath is { Length: > 0 } t ? System.IO.Path.Combine(Paths.PersistentData, t) : null;
            SupportsReasoningEffort = GgufReader.SupportsReasoningEffort(fullPath, tmplPath);
            // The file is the truth, whatever the flag said.
            if (!MTP && GgufReader.HasMtpHead(fullPath))
                MTP = true;
        }
        else
        {
            FileSizeBytes = 0;
            KvArch = null;
            SupportsReasoningEffort = false;
        }
    }
}
