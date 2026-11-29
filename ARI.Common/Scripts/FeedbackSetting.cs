using System.Text.Json;
using System.Text.Json.Nodes;

namespace ARI.Common;

/// <summary>
/// The feedback switch: whether people can rate Ari's replies, whole or in part (select text, thumbs up or down). On by default.
/// Off, the thumbs and the selection pop-up are hidden and the API refuses new ratings; ratings already saved are kept.
/// Stored as <c>Feedback.Enabled</c> in AriConfig.json and cached.
/// </summary>
public static class FeedbackSetting
{
    private static readonly object gate = new();
    private static bool? cached;

    public static bool Enabled
    {
        get { lock (gate) return cached ??= Read(); }
    }

    public static void Set(bool enabled)
    {
        lock (gate)
        {
            JsonNode? root = File.Exists(Paths.AriConfig)
                ? JsonNode.Parse(File.ReadAllText(Paths.AriConfig), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })
                : new JsonObject();
            if (root is not JsonObject obj) throw new InvalidOperationException("AriConfig.json is not a JSON object.");
            if (obj["Feedback"] is not JsonObject section) obj["Feedback"] = section = new JsonObject();
            section["Enabled"] = enabled;
            File.WriteAllText(Paths.AriConfig, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            cached = enabled;
        }
    }

    private static bool Read()
    {
        try
        {
            if (!File.Exists(Paths.AriConfig)) return true;
            JsonNode? root = JsonNode.Parse(File.ReadAllText(Paths.AriConfig),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            return root?["Feedback"]?["Enabled"]?.GetValue<bool>() ?? true;
        }
        catch { return true; }
    }
}
