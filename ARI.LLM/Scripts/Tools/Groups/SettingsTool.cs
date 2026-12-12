using System.Text.Json;
using ARI.Common;

namespace ARI.LLM;

/// <summary>Her own settings, changed when the owner asks. Accounts, security, Dev Mode and her persona are deliberately not here.</summary>
internal sealed class SettingsTool(Thread thread) : Tool
{
    private sealed record Setting(string Name, string What, string[] Values, Func<LLMModule, string> Get, Action<LLMModule, string> Set, bool NeedsApproval = false);

    private static readonly string[] onOff = ["on", "off"];
    private static string OnOff(bool on) => on ? "on" : "off";

    private static readonly Setting[] all =
    [
        new("dreaming", "thinking on your own while nobody is talking to you", onOff, l => OnOff(l.DreamingEnabled), (l, v) => l.DreamingEnabled = v == "on"),
        new("reasoning_effort", "how long you think before answering", ReasoningEffortStore.Levels, _ => ReasoningEffortStore.Levels[ReasoningEffortStore.Step],
            (_, v) => ReasoningEffortStore.Step = Array.IndexOf(ReasoningEffortStore.Levels, v)),
        new("reply_feedback", "thumbs up and down under your replies", onOff, _ => OnOff(UserSettings.Feedback.Enabled), (_, v) => UserSettings.Feedback.Set(v == "on")),
        new("keep_expired_chats", "saving whole conversations after they expire, everyone's included", onOff, _ => OnOff(UserSettings.PersistedThreads.Enabled), (_, v) => UserSettings.PersistedThreads.Set(v == "on"), NeedsApproval: true),
        new("remember_other_people", "remembering what people other than the owner say to you", onOff, _ => OnOff(UserSettings.EngramOthers.Enabled), (_, v) => UserSettings.EngramOthers.Set(v == "on"), NeedsApproval: true),
    ];

    internal override string Name => "settings";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "settings",
            description = "Read or change your own settings, only when the owner asks. With no arguments it lists each one and its value now: " +
                          string.Join("; ", all.Select(s => $"{s.Name} ({s.What}; {string.Join("/", s.Values)})")) + ". Anything else is in the control panel, for them to change.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    setting = new { type = "string", @enum = all.Select(s => s.Name).ToArray() },
                    value   = new { type = "string", description = "The new value. Needed to change anything; without it the setting is only read." },
                }
            }
        }
    };

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        if (Modules.Llm is not LLMModule llm)
            return "Error: settings aren't available right now.";
        if (!thread.IsAdminChat)
            return "Error: only the owner can change settings, in the app.";
        JsonElement args = ToolArgs.Parse(argsJson);
        string name = ToolArgs.Str(args, "setting").ToLowerInvariant(), value = ToolArgs.Str(args, "value").ToLowerInvariant();
        if (name.Length == 0)
            return string.Join("\n", all.Select(s => $"{s.Name}: {s.Get(llm)} ({s.What})")) + "\nNothing was changed. To change one, call settings with setting and value.";
        if (all.FirstOrDefault(s => s.Name == name) is not { } setting)
            return $"Error: there is no setting '{name}'. You can change: {string.Join(", ", all.Select(s => s.Name))}.";
        string before = setting.Get(llm);
        if (value.Length == 0)
            return $"{setting.Name} is {before}. This only read it and changed NOTHING. To change it, call settings again with value set to {string.Join(" or ", setting.Values.Where(v => v != before))}.";
        value = value is "true" or "yes" or "enabled" && setting.Values == onOff ? "on" : value is "false" or "no" or "disabled" && setting.Values == onOff ? "off" : value;
        if (!setting.Values.Contains(value))
            return $"Error: {setting.Name} can be {string.Join(", ", setting.Values)}.";
        if (value == before)
            return $"{setting.Name} is already {before}.";
        if (setting.NeedsApproval && await ToolApprovals.DecideAsync(thread, "Change a privacy setting", $"{setting.Name}: {before} → {value} ({setting.What})") == ApprovalDecision.Deny)
            return "The owner didn't approve this, so nothing was changed. Don't try it another way.";
        try { setting.Set(llm, value); }
        catch (Exception ex) { return $"Error: it couldn't be saved: {ex.Message}"; }
        return setting.Get(llm) == value ? $"{setting.Name} was {before} and is now {value}." : $"Error: {setting.Name} is still {setting.Get(llm)}.";
    }
}
