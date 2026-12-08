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

    private static readonly System.Text.RegularExpressions.Regex splitPart =
        new(@"-(\d{5})-of-(\d{5})\.gguf$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // A split GGUF (name-00001-of-00003.gguf) is loaded by llama.cpp from its first part, with the rest beside it.
    // Given any part's name or URL, returns every part's in order; anything else comes back as itself.
    public static List<string> SplitParts(string pathOrUrl)
    {
        System.Text.RegularExpressions.Match m = splitPart.Match(pathOrUrl);
        if (!m.Success || !int.TryParse(m.Groups[2].Value, out int count) || count < 1)
            return [pathOrUrl];
        string stem = pathOrUrl[..m.Index];
        return Enumerable.Range(1, count).Select(i => $"{stem}-{i:D5}-of-{m.Groups[2].Value}.gguf").ToList();
    }

    public void RefreshDownloadedState(string modelsPath)
    {
        string fullPath = System.IO.Path.Combine(modelsPath, Path);
        List<string> parts = SplitParts(fullPath);
        Downloaded = parts.All(File.Exists);
        if (Downloaded)
        {
            FileSizeBytes = parts.Sum(p => new FileInfo(p).Length);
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
