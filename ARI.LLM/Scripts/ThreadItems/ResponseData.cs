using System.Text.Json.Serialization;

namespace ARI.LLM;

public sealed class ResponseData
{
    public int CompletionTokens { get; set; }
    public int OutputTokenLimit { get; set; }
    public int PromptTokens { get; set; }
    public int PrefilledPromptTokens { get; set; } = -1;
    public int ContextTokenLimit { get; set; }
    public bool HadImageAttachments { get; set; }
    public int EstimatedTextPromptTokens { get; set; }
    public int ImageTokenLimit { get; set; }
    public double PrefillTokPerSec { get; set; }

    [JsonIgnore]
    public string? DebugRequestJson { get; set; }
    [JsonIgnore]
    public string? DebugResponseText { get; set; }
}
