using System.Text.Json;
using System.Text.Json.Nodes;
using ARI.LLM;

namespace ARI.API;

// Typed events carry only what is new, instead of the whole reply so far with markers.
public sealed class StreamEvents(JsonSerializerOptions json)
{
    private int nextId;
    private List<JsonNode> previous = [];

    public string Format(string name, object? data)
        => $"id: {++nextId}\nevent: {name}\ndata: {JsonSerializer.Serialize(data ?? new { }, json)}\n\n";

    public IEnumerable<string> FromAccumulated(string accumulated)
    {
        if (accumulated.StartsWith("[REWRITE]", StringComparison.Ordinal))
        {
            // Nothing in the reply so far moves until the rewrite lands.
            string[] parts = accumulated["[REWRITE]".Length..].Split('\u0001');
            yield return Format("message.rewrite", new { oldText = parts.ElementAtOrDefault(0), newText = parts.ElementAtOrDefault(1), style = parts.ElementAtOrDefault(2) ?? "cursor" });
            yield break;
        }

        if (accumulated.StartsWith("[SPLIT]", StringComparison.Ordinal))
        {
            string[] parts = accumulated["[SPLIT]".Length..].Split('\u0001');
            // What follows is a new message.
            previous = [];
            // The sender id is missing in notices from older servers.
            bool hasId = parts.Length >= 4;
            yield return Format("message.split", new { kind = parts.ElementAtOrDefault(0), user = parts.ElementAtOrDefault(1), clientId = hasId && parts[2].Length > 0 ? parts[2] : null, text = hasId ? string.Join('\u0001', parts.Skip(3)) : parts.ElementAtOrDefault(2) });
            yield break;
        }

        List<JsonNode> now = ContentBlock.Parse(accumulated)
            .Where(b => b.IsVisible)
            .Select(b => JsonSerializer.SerializeToNode(b, json)!)
            .ToList();

        for (int i = 0; i < now.Count; i++)
        {
            if (i >= previous.Count)
            {
                yield return Format("block.start", new { index = i, block = now[i] });
                continue;
            }

            string before = previous[i].ToJsonString(), after = now[i].ToJsonString();
            if (before == after)
                continue;

            bool bothText = Type(previous[i]) == "text" && Type(now[i]) == "text";
            string oldText = bothText ? previous[i]["text"]?.GetValue<string>() ?? "" : "";
            string newText = bothText ? now[i]["text"]?.GetValue<string>() ?? "" : "";
            if (bothText && newText.StartsWith(oldText, StringComparison.Ordinal) && newText.Length > oldText.Length)
                yield return Format("text.delta", new { index = i, text = newText[oldText.Length..] });
            else
                yield return Format("block.update", new { index = i, block = now[i] });
        }
        previous = now;
    }

    private static string? Type(JsonNode n) => n["type"]?.GetValue<string>();
}
