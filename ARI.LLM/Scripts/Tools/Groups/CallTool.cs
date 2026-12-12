using System.Text.Json;
using ARI.Common;

namespace ARI.LLM;

internal sealed class CallTool(Thread thread) : Tool
{
    internal override string Name => "call";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "call",
            description = "Ring someone for a voice call in the A·R·I app, when you are asked to call. With no 'person' it rings whoever you're talking to, in this conversation. This can't ring Discord or a phone number.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    opener = new { type = "string", description = "The first thing you say when they pick up, one or two spoken sentences, word for word: real names, never a placeholder. If they don't pick up it is left for them as a message." },
                    minutes_from_now = new { type = "integer", description = "0 to ring now. \"In ten minutes\" is 10; for a clock time, work it out with get_time first." },
                    person = new { type = "string", description = "Someone else with an account here, by name. Leave out for the person you're talking to." },
                    device = new { type = "string", description = "Ring only this one, e.g. 'phone' or 'Mac'. Leave out to ring everything they have." },
                    brief  = new { type = "string", description = "Needed with 'person': why you are calling, what to ask and what is wanted back. They see nothing from this conversation, so include only what may be told to them." },
                },
                required   = new[] { "opener", "minutes_from_now" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson) => Task.FromResult<ToolResult>(Ring(ToolArgs.Parse(argsJson)));

    private string Ring(JsonElement args)
    {
        if (Modules.Llm is not LLMModule llm)
            return "Error: calls aren't available right now.";
        string opener = ToolArgs.Str(args, "opener"), who = ToolArgs.Str(args, "person"), brief = ToolArgs.Str(args, "brief");

        Person? person = null;
        if (who.Length > 0)
        {
            if (!thread.IsAdminChat)
                return "Error: only an admin can have you call other people.";
            List<Person> everyone = Modules.People?.Invoke().ToList() ?? [];
            List<Person> found = Match(everyone, who, p => [p.Name, p.Username]);
            if (found.Count == 0)
                return $"Error: nobody called \"{who}\" has an account here. Accounts: {string.Join(", ", everyone.Select(p => p.Name))}.";
            if (found.Count > 1)
                return $"Several people match; ask which is meant: {string.Join(", ", found.Select(p => $"{p.Name} ({p.Username})"))}.";
            // Asking to be rung by name is still this conversation.
            person = found[0].Id == thread.OwnerId ? null : found[0];
            if (person is not null && brief.Length == 0)
                return "Error: 'brief' is required to call someone else.";
        }
        if (person is null && (thread.Medium == ThreadMedium.Channel || thread.OwnerId is not { Length: > 0 }))
            return "Error: calls only work from the A·R·I app's own conversations, so this one can't be rung.";

        string owner = person?.Id ?? thread.OwnerId!, name = person?.Name ?? "them";
        string? device = null;
        if (ToolArgs.Str(args, "device") is { Length: > 0 } wanted)
        {
            List<string> devices = Modules.WebPush?.DevicesOf(owner).ToList() ?? [];
            List<string> found = Match(devices, wanted, d => [d]);
            if (found.Count != 1)
                return devices.Count == 0
                    ? "Error: none of their devices can be rung by name yet. Each has to open A·R·I once with notifications allowed. Leave 'device' out to try everything."
                    : $"Error: {(found.Count == 0 ? $"there is no \"{wanted}\"" : "several devices match")}. Their devices: {string.Join(", ", devices)}.";
            device = found[0];
        }

        if (ToolArgs.TryInt(args, "minutes_from_now", out int wait) && wait > 0)
        {
            if (person is not null)
                return "Error: only the person you're talking to can be called later. Nothing was set.";
            if (Modules.Calendar is not { } calendar)
                return "Error: the calendar isn't running, so a call can't be set for later. Nothing was set.";
            DateTime at = DateTime.Now.AddMinutes(wait);
            calendar.CreateReminder("Call", at, $"You promised to call them now. Your opening words: {opener}\nSay just that, in your own voice.",
                ReachBy.Tag(LLMModule.TagReminderThread(null, thread.Key), ReachBy.CALL), null, null);
            return $"Set: you'll ring them at {at:HH:mm}. You have NOT rung them yet.";
        }

        PhoneCall? call = person is null ? llm.Calls.Start(thread.Key, owner, opener, device: device) : llm.CallPerson(thread.Key, person, device, opener, brief);
        if (call is null)
            return $"Error: {(person is null ? "they are" : name + " is")} already being rung.";
        string where = device is null ? "" : $" on the {device}";
        return person is null
            ? $"Ringing{where} for up to {PhoneCalls.RING_SECONDS} seconds. Don't wait for it: if they pick up you'll be speaking to them here, and if not your opener is left as a message."
            : $"Ringing {name}{where} for up to {PhoneCalls.RING_SECONDS} seconds. Don't wait for it: this conversation is told whether they answered, and what they said once the call ends.";
    }

    // The exact name wins; otherwise any whose name holds what was asked for ("phone" finds "Android phone" and "iPhone").
    private static List<T> Match<T>(List<T> all, string wanted, Func<T, string[]> names)
    {
        List<T> exact = all.Where(x => names(x).Any(n => n.Equals(wanted, StringComparison.OrdinalIgnoreCase))).ToList();
        return exact.Count > 0 ? exact : all.Where(x => names(x).Any(n => n.Contains(wanted, StringComparison.OrdinalIgnoreCase))).ToList();
    }
}

// Only in a voice conversation, where "call" isn't offered: with both in front of her she tried to ring someone already talking to her.
internal sealed class HangUpTool(Thread thread) : Tool
{
    internal override string Name => "hang_up";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "hang_up",
            description = "End this voice call once you've finished speaking, when they say goodbye or ask you to hang up. Say a short goodbye in the same reply.",
            parameters  = new { type = "object", properties = new { } }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson) =>
        Task.FromResult<ToolResult>(Modules.Llm is LLMModule llm && llm.HangUp(thread.Key)
            ? "The call ends when you finish speaking. Say a short goodbye now."
            : "Error: there is no voice call on in this conversation.");
}
