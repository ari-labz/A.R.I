using System.Text.Json.Serialization;

namespace ARI.LLM;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Prompt),          "userMessage")]
[JsonDerivedType(typeof(InternalPrompt),  "internalPrompt")]
[JsonDerivedType(typeof(Response),        "ariResponse")]
[JsonDerivedType(typeof(CommandInput),    "commandInput")]
[JsonDerivedType(typeof(CommandResponse), "commandResponse")]
[JsonDerivedType(typeof(EngramEvent),     "engramEvent")]
public abstract class ThreadItem
{
    public DateTime Timestamp { get; init; } = DateTime.Now;

    [JsonIgnore]
    public bool IsVisible { get; set; } = true;

    // Null means the item is not in the context.
    [JsonIgnore]
    public virtual string? Message => null;

    [JsonIgnore]
    public virtual string? ContextText => Message;

    [JsonIgnore]
    public virtual string AuthorName { get; init; } = string.Empty;
}
