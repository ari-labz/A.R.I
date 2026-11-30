using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal static class SharedPrompts
{
    private static Dictionary<string, string> toolSystemPrompts = new();

    internal static void Load(Dictionary<string, string>? toolSystem)
    {
        toolSystemPrompts = toolSystem ?? new();
    }

    private static string Get(Dictionary<string, string> src, string section, string key)
    {
        if (src.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v))
            return v;
        Shared.Logger.LogError("[Prompts] Shared.{Section}.{Key} is missing from Agents.json — the model will " +
                               "receive nothing in its place.", section, key);
        return "";
    }

    private static string Sub(string text, (string Token, string Value)[] tokens)
    {
        foreach ((string token, string value) in tokens)
            text = text.Replace($"{{{token}}}", value);
        return text;
    }

    /// ##########################
    ///     ToolSystem
    /// ##########################
    internal static string ToolSystemBlock => Get(toolSystemPrompts, "ToolSystem", "Block");
    /// ##########################
}
