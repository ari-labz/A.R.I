using System.Collections.Concurrent;
using System.Text.Json;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

/// <summary>How big the fixed part of each agent's prompt is (system prompt + tool list), checked against a budget. A small local
/// model re-reads all of it whenever the tool list changes, so a pipeline that grows past its budget is logged as a warning.
/// Budgets in prompt_budgets.json ({"Dialogue": 9000, …}, in tokens); defaults below. Sizes are also in DTI (system_tokens,
/// tool_schema_tokens) on every request.</summary>
internal static class PromptBudget
{
    private static readonly Dictionary<string, int> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Dialogue"] = 12000, ["Speech"] = 6000, ["Reminder"] = 5000, ["Engram"] = 8000, ["Recall"] = 8000,
    };
    private static readonly ConcurrentDictionary<string, int> lastLogged = new();

    private static int BudgetFor(string agent)
    {
        try
        {
            string file = Path.Combine(Paths.PersistentData, "prompt_budgets.json");
            if (File.Exists(file))
            {
                using JsonDocument d = JsonDocument.Parse(File.ReadAllText(file));
                foreach (JsonProperty p in d.RootElement.EnumerateObject())
                    if (p.Name.Equals(agent, StringComparison.OrdinalIgnoreCase) && p.Value.TryGetInt32(out int n))
                        return n;
            }
        }
        catch { }
        return Defaults.TryGetValue(agent, out int d0) ? d0 : 0;
    }

    internal static void Check(string agent, int systemChars, int toolChars, int toolCount)
    {
        int tokens = (systemChars + toolChars) / 4;
        int budget = BudgetFor(agent);
        // Log when the size moves by more than ~5%, so the log shows growth without a line per request.
        if (lastLogged.TryGetValue(agent, out int prev) && Math.Abs(prev - tokens) < Math.Max(200, prev / 20))
            return;
        lastLogged[agent] = tokens;
        if (budget > 0 && tokens > budget)
            Shared.Logger.LogWarning("[PromptBudget] {Agent} prompt is ~{Tokens} tokens (system ~{Sys}, {Count} tools ~{Tools}), over its budget of {Budget}.",
                agent, tokens, systemChars / 4, toolCount, toolChars / 4, budget);
        else
            Shared.Logger.LogInformation("[PromptBudget] {Agent} prompt is ~{Tokens} tokens (system ~{Sys}, {Count} tools ~{Tools}){Budget}.",
                agent, tokens, systemChars / 4, toolCount, toolChars / 4, budget > 0 ? $", budget {budget}" : "");
    }
}
