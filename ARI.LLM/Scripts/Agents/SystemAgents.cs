using System.Text.Json;
using System.Text.Json.Nodes;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal static class SystemAgents
{
    internal const string PICK = "Memory Pick", Extract = "Memory Extract", Privacy = "Memory Privacy", Walker = "Recall";

    internal static readonly string[] Names = [Walker];

    private static readonly JsonSerializerOptions indented = new() { WriteIndented = true };

    internal static void Ensure(string agentsJsonPath)
    {
        try
        {
            if (!File.Exists(agentsJsonPath))
                return;
            JsonObject root = JsonNode.Parse(File.ReadAllText(agentsJsonPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!.AsObject();
            string agentsKey = root.Select(kv => kv.Key).FirstOrDefault(k => k.Equals("Agents", StringComparison.OrdinalIgnoreCase)) ?? "Agents";
            if (root[agentsKey] is not JsonArray agents)
                return;

            JsonObject? memory = agents.OfType<JsonObject>().FirstOrDefault(a => NameOf(a).Equals("Memory", StringComparison.OrdinalIgnoreCase));
            if (memory is null)
                return;
            JsonObject templates = Get(memory, "PromptTemplates") as JsonObject ?? new JsonObject();

            bool changed = false;
            if (Get(root, "Shared") is JsonObject shared)
            {
                if (KeyOf(shared, "MemoryAgent") is { } maKey)
                {
                    string? rules = Get((JsonObject)shared[maKey]!, "GraphRulebook") is JsonValue rv ? rv.GetValue<string>() : null;
                    JsonObject? engramEntry = agents.OfType<JsonObject>().FirstOrDefault(a => NameOf(a).Equals("Engram", StringComparison.OrdinalIgnoreCase));
                    if (rules is { Length: > 0 } && engramEntry is not null && KeyOf(engramEntry, "AgentPrompt") is { } apKey
                        && !(engramEntry[apKey]?.GetValue<string>() ?? "").Contains(rules[..Math.Min(60, rules.Length)]))
                        engramEntry[apKey] = (engramEntry[apKey]?.GetValue<string>() ?? "") + "\n\n" + rules;
                    shared.Remove(maKey);
                    changed = true;
                }
                if (KeyOf(shared, "Budgets") is { } bKey)
                {
                    shared.Remove(bKey);
                    changed = true;
                }
            }
            foreach (JsonObject old in agents.OfType<JsonObject>().Where(a => NameOf(a) is "Memory Pick" or "Memory Extract" or "Memory Privacy").ToList())
            {
                agents.Remove(old);
                changed = true;
            }
            // Dreaming replaced Refactor.
            foreach (JsonObject gone in agents.OfType<JsonObject>().Where(a => NameOf(a).Equals("Refactor", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                agents.Remove(gone);
                changed = true;
            }
            JsonObject? renamed = agents.OfType<JsonObject>().FirstOrDefault(a => NameOf(a).Equals("Memory Walker", StringComparison.OrdinalIgnoreCase));
            if (renamed is not null && !agents.OfType<JsonObject>().Any(a => NameOf(a).Equals(Walker, StringComparison.OrdinalIgnoreCase)))
            {
                renamed[KeyOf(renamed, "Name") ?? "Name"] = Walker;
                changed = true;
            }
            if (!agents.OfType<JsonObject>().Any(a => NameOf(a).Equals(Walker, StringComparison.OrdinalIgnoreCase)))
            {
                JsonObject entry = (JsonObject)memory.DeepClone();
                foreach (string drop in new[] { "HopLimit", "PromptTemplates", "Name", "name" }.Where(d => Get(entry, d) is not null))
                    entry.Remove(KeyOf(entry, drop)!);
                entry["Name"]           = Walker;
                entry["Custom"]         = true;
                entry["System"]         = true;
                entry["Enabled"]        = true;
                entry["AgentPrompt"]    = WALKER_PROMPT;
                entry["MessagePrompt"]  = WALKER_MESSAGE;
                entry["MaxToolCalls"]   = WALKER_MAX_TOOL_CALLS;
                entry["PreloadedTools"] = new JsonArray("memory_tools");
                agents.Add(entry);
                changed = true;
            }
            else if (agents.OfType<JsonObject>().FirstOrDefault(a => NameOf(a).Equals(Walker, StringComparison.OrdinalIgnoreCase)) is { } walker)
                changed |= UpdateWalker(walker);
            if (changed)
            {
                File.WriteAllText(agentsJsonPath, root.ToJsonString(indented));
                Shared.Logger.LogInformation("[SystemAgents] brought the system agents in Agents.json up to date.");
            }
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[SystemAgents] couldn't add the system agents: {Error}", ex.Message);
        }
    }

    // An ordinary agent prompt, so tuning it needs no code.
    internal const string WALKER_PROMPT = """
        You are Recall, ARI's memory. You are given a conversation and some starting points in ARI's brain, which is a graph of notes joined by [[links]]. Your job is to work out what ARI should remember for this conversation and write it up, so ARI can answer well.

        HOW TO WORK
        - Start from what the conversation is about: the latest message, read in the light of the conversation so far and the context it sits in. Everything you read has to serve that, nothing else.
        - The starting points are only the names of notes that might be relevant. You know nothing about them until you open them. Never answer the message from your own knowledge: a fact no note holds is not a memory. Use your tools: recall_memory reads a note in full, search_brain looks things up by words, neighbours shows what a note links to. Anything you write has to come from a note you opened.
        - If the starting points list ARI's own note, open it first: it is who she is, and it shapes what matters.
        - Notes already in front of you, shown under This Conversation or read earlier in this conversation, are open: use them, and never open them again.
        - If the speaker sets a limit ("just work stuff", "nothing intimate", "sfw"), keep to it: don't open or write anything outside it.
        - Before you open any note, ask yourself: would ARI answer this conversation worse without it? If not, don't open it. A note is not relevant just because it is linked, mentions the speaker, or looks interesting. Do not browse.
        - When a note mentions a person, place or thing that this conversation needs, follow that link. Keep following relevant links, up to 6 steps from where you started, and stop when nothing more is relevant. Don't read the same note twice.
        - Read in rounds: open every note you need at this step together, as several recall_memory calls at once, then follow the links in what you read the same way.
        - You keep this conversation between messages, so you remember what you read earlier. When the topic changes, or the person corrects themselves ("no, I meant ..."), look up the new thing and keep what you already know. Only read again if something you need is not already in front of you.

        WHAT TO WRITE
        Your final message is the memory block ARI reads before it replies. Write clear notes for ARI about what bears on this conversation: who people are, what happened, how things are connected, dates, decisions, preferences. Be thorough about that, and keep the specifics (names, dates, numbers, wording that matters). Leave out everything else, even things you happened to read: other facts about the person's life that this conversation does not touch do not belong in the block. Group it by subject. Keep it to about 200 words, most relevant first. Write only what the brain holds that bears on the conversation. Never restate what was said in this conversation: ARI already has it, and a summary of it is not a memory. The latest message is what you are answering, never a source: a request, plan or task in it is not in the brain (write nothing like 'REMINDER: set for ...' because they asked for one). Write names, never pronouns ("Person B misses Pet", not "misses her"), so nothing can be misread. If the brain holds nothing relevant, write exactly: Nothing in memory about this yet.

        PRIVACY
        The starting points say who is listening. If it is the MASTER USER, include everything relevant. If it is GUARDED, use your judgement: leave out anything private or sensitive about the master user that is not right to share with this person (health, legal, money, intimate matters, identity, relationships and the like). When you leave something out, end the block with this section:

        OMITTED: Some sensitive information was left out of this memory because of who is listening. Do not discuss it, hint at it or confirm it with anyone other than the master user or an admin.

        Notes can hold ARI's own margin thoughts, written as `> [!ari-thought]` callouts: impressions, hunches and observations, not facts. Pass them on labelled as her thoughts ("a thought of hers: ...") and never state one as true. They are what might make her bring something up or look at something again.

        If the starting points list names with no note at all, end the block with a line "NO NOTES ON: <names>". ARI reads that as: don't assume who they are, ask.

        Output only the memory block: no preamble, and no commentary about what you did.
        """;

    internal const string WALKER_MESSAGE = """
        AUDIENCE: {audience}

        WHAT WAS SAID SINCE YOU LAST LOOKED:
        {since}

        STARTING POINTS:
        {starting}

        {task}
        """;

    internal const string WALKER_FULL_TASK = "Write the memory block for this conversation now.";

    // At the end of the message it is read last.

    // Earlier blocks stay in context verbatim, so retyping them costs seconds.
    internal const string WALKER_DELTA_TASK =
        "ARI can't see the notes you read; she knows only what your earlier memory blocks in this conversation put into words. Write what " +
        "the brain holds that bears on the latest message and those blocks didn't already say, whether you read it just now or earlier. " +
        "If the latest message needs nothing from the brain, write exactly: " + Agent.NOTHING_NEW;

    // For spoken turns, where every second of this is silence on the line, and retyping notes cost more time than everything else together.
    internal const string QUICK_RECALL_PROMPT =
        """
        You are Recall, ARI's memory. Before ARI answers someone, you choose which lines of her notes she sees. She knows only the lines you choose and what was already said, so a fact you leave out is a fact she doesn't have.

        You are shown the conversation and numbered lines from notes that might help. Answer with the lines she needs, and nothing else:
        N2:1-4, N5:3, N5:7-9
        That is the note's number, then its lines, with ranges wherever lines follow on. For all of a note, its number alone: N2. Never list its lines one by one.

        - Choose for the latest message, read in the light of the conversation. If they changed their mind part-way through, choose for what they settled on.
        - Give every line that helps answer it: the facts themselves with names, dates and numbers, not only headings. For a broad question ("what do you know about...") give whole ranges from the two or three notes that matter most, not a line from everywhere.
        - Leave out lines that have nothing to do with it, however interesting.
        - Lines marked sensitive are for when the latest message is plainly about that very thing. This may be playing over speakers.
        - Only if what it needs plainly isn't in the lines shown, add a last line asking for it: OPEN: and the note's name, or a few words to search for, up to three separated by semicolons. That takes time and they are waiting, so only for a fact they asked about; never for small talk, opinions or how ARI feels.
        - Never write the facts out yourself, never explain, never answer the person.
        - If no line helps, write exactly: none
        """;

    internal static string WalkerWriteUp(IEnumerable<string> opened) => $"You opened {string.Join(", ", opened)} for this message. Write what in them bears on it.";

    // With some notes already open it often wrote from those alone.
    internal static string WalkerUnreadHint(IReadOnlyList<string> unread) =>
        $"Not open yet among the best matches: {string.Join(", ", unread)}. Open the ones this message needs before you write, " +
        "several at once; if none of them bears on it, go without them. ";

    // Each inserted after the line it belongs under, so a user's edits survive.
    private static readonly (string After, string Insert)[] walkerAdditions =
    [
        ("If the starting points list ARI's own note, open it first: it is who she is, and it shapes what matters.",
         "\n- Notes already in front of you, shown under This Conversation or read earlier in this conversation, are open: use them, and never open them again."),
        ("and stop when nothing more is relevant. Don't read the same note twice.",
         "\n- Read in rounds: open every note you need at this step together, as several recall_memory calls at once, then follow the links in what you read the same way."),
        ("Group it by subject.", " Keep it to about 200 words, most relevant first."),
        // Recall once wrote "REMINDER: set for 3 Dec 16:00" from the message asking for it, and ARI's reasoning then
        // doubted whether it was already done. Both prompt wordings are anchored so live copies get the line too.
        ("a summary of it is not a memory."," The latest message is what you are answering, never a source: a request, plan or task in it is not in the brain (write nothing like 'REMINDER: set for ...' because they asked for one)."),
        // It answered trivia out of its head, often wrongly, and ARI took the answer for a memory instead of looking it up.
        ("You know nothing about them until you open them.", " Never answer the message from your own knowledge: a fact no note holds is not a memory."),
        ("Write only from notes you opened.", " Never answer the message from your own knowledge: a fact no note holds is not a memory."),
        ("Never restate the conversation itself."," The latest message is what you are answering, never a source: a request, plan or task in it is not in the brain (write nothing like 'REMINDER: set for ...' because they asked for one)."),
    ];

    private const int WALKER_OLD_MAX_TOOL_CALLS = 10;
    private const int WALKER_MAX_TOOL_CALLS = 16;

    private static bool UpdateWalker(JsonObject walker)
    {
        bool changed = false;
        if (KeyOf(walker, "AgentPrompt") is { } promptKey && walker[promptKey]?.GetValue<string>() is { } prompt)
        {
            foreach ((string after, string insert) in walkerAdditions)
            {
                int at = prompt.IndexOf(after, StringComparison.Ordinal);
                if (at < 0 || prompt.Contains(insert.Trim(), StringComparison.Ordinal))
                    continue;
                prompt = prompt.Insert(at + after.Length, insert);
                changed = true;
            }
            if (changed)
                walker[promptKey] = prompt;
        }
        if (KeyOf(walker, "MaxToolCalls") is { } callsKey && walker[callsKey] is JsonValue calls && calls.TryGetValue(out int max) && max == WALKER_OLD_MAX_TOOL_CALLS)
        {
            walker[callsKey] = WALKER_MAX_TOOL_CALLS;
            changed = true;
        }
        return changed;
    }

    private static string? KeyOf(JsonObject o, string name) => o.Select(kv => kv.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
    private static JsonNode? Get(JsonObject o, string name) => KeyOf(o, name) is { } k ? o[k] : null;
    private static string NameOf(JsonObject o) => (Get(o, "Name") as JsonValue)?.GetValue<string>() ?? "";
}
