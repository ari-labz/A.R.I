using System.Text.Json;
using ARI.BrainVault;

namespace ARI.LLM;

// Writes go through the guarded save path.

file static class Args
{
    internal static JsonElement Parse(string json)
    {
        try { return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json).RootElement; }
        catch { return JsonDocument.Parse("{}").RootElement; }
    }
    internal static string Str(this JsonElement el, string prop, string fallback = "")
        => el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
    internal static int Int(this JsonElement el, string prop, int fallback)
        => el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;
    internal static List<string> Arr(this JsonElement el, string prop)
        => el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : new();
}

/// ##########################
///     neighbours
/// ##########################
// Reindexes first so it sees the latest edits.
internal sealed class Neighbours : Tool
{
    internal override string     Name   => "neighbours";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "neighbours",
            description = "Return the neighbourhood around a seed note as an adjacency skeleton (path [type], ← inbound, → outbound).",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    seed  = new { type = "string", description = "Title or path of the note to start from." },
                    depth = new { type = "integer", description = "Max hops out from the seed (default 6)." },
                    cap   = new { type = "integer", description = "Max nodes to return, nearest first (default 1000)." }
                },
                required = new[] { "seed" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        JsonElement a = Args.Parse(argsJson);
        string seed = a.Str("seed");
        if (seed.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'seed' is required.");
        Brain.Index();
        string? skeleton = Brain.Skeleton(seed, a.Int("depth", 2), a.Int("cap", 50));
        return Task.FromResult<ToolResult>(skeleton is null ? $"No note found for seed '{seed}'." :
            skeleton.Length == 0 ? $"'{seed}' has no connections." : skeleton);
    }
}
/// ##########################


/// ##########################
///     search_brain
/// ##########################
// A raw file search sees only file names, not aliases.
internal sealed class SearchBrain(Thread? thread = null) : Tool
{
    private const int DEFAULT_LIMIT = 15;

    internal override string     Name   => "search_brain";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "search_brain",
            description = "Search notes by title, alias, or content. Plain words only (not regex). Returns 'title — name' ranked by relevance — that name is what recall_memory/edit_memory take.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    query = new { type = "string",  description = "Plain words to look up, e.g. 'Person A' or 'holiday plans'. Not a regex or glob." },
                    limit = new { type = "integer", description = $"Max results to return (default {DEFAULT_LIMIT})." }
                },
                required = new[] { "query" }
            }
        }
    };

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        JsonElement a = Args.Parse(argsJson);
        string query = a.Str("query").Trim();
        if (query.Length == 0)
            return "Error: 'query' is required.";
        int limit = Math.Clamp(a.Int("limit", DEFAULT_LIMIT), 1, 50);

        Brain.Index();
        List<string> terms = System.Text.RegularExpressions.Regex
            .Split(query, @"[^a-zA-Z0-9']+")
            .Select(t => t.Trim('\''))
            .Where(t => t.Length > 0)
            .ToList();
        List<SearchResult> hits = Brain.Search(terms, limit);
        if (thread is not null && hits.Count > 0)
            hits = MoodAnchors.Rank(thread.Key, hits);

        // Notes that say it in other words, which the keywords missed.
        HashSet<string> found = hits.Select(h => h.Note.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<Note> byMeaning = new();
        try
        {
            using CancellationTokenSource timeout = new(MEANING_TIMEOUT_MS);
            byMeaning = (await NoteVectors.NearestAsync(query, MEANING_LIMIT, MEANING_FLOOR, timeout.Token))
                .Select(n => n.Note)
                .Where(n => !found.Contains(n.Name))
                .Where(n => thread?.IsGuarded != true || !n.Path.StartsWith("Private/", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (OperationCanceledException) { }

        if (hits.Count == 0 && byMeaning.Count == 0)
            return $"No notes found for '{query}'. It likely has no note yet.";
        IEnumerable<string> lines = hits.Select(h => $"{h.Note.Title} — {h.Note.Name}")
            .Concat(byMeaning.Select(n => $"{n.Title} — {n.Name} (close in meaning)"));
        return string.Join('\n', lines);
    }

    private const int MEANING_LIMIT = 5;
    private const double MEANING_FLOOR = 0.28;
    private const int MEANING_TIMEOUT_MS = 2000;
}
/// ##########################


/// ##########################
///     merge_notes
/// ##########################
internal sealed class MergeNotesTool : Tool
{
    internal override string Name => "merge_notes";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "merge_notes",
            description = "Merge duplicate notes. 'from' is folded into 'into': aliases transferred, references repointed, 'from' deleted.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    from = new { type = "string", description = "Title of the duplicate to fold away (the loser)." },
                    into = new { type = "string", description = "Title of the canonical note to keep (the winner)." }
                },
                required = new[] { "from", "into" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        JsonElement a = Args.Parse(argsJson);
        string from = a.Str("from"), into = a.Str("into");
        if (from.Length == 0 || into.Length == 0)
            return Task.FromResult<ToolResult>("Error: both 'from' and 'into' are required.");
        try
        {
            bool ok = Brain.MergeNotes(from, into);
            return Task.FromResult<ToolResult>(ok ? $"Merged '{from}' into '{into}' ('{from}' kept as an alias)."
                                      : $"Merge failed — '{from}' or '{into}' not found, or they are the same note.");
        }
        catch (Exception ex) { return Task.FromResult<ToolResult>($"Merge failed: {ex.Message}"); }
    }
}
/// ##########################


/// ##########################
///     recall_memory
/// ##########################
internal sealed class RecallMemory(Thread? thread = null) : Tool
{
    internal override string     Name   => "recall_memory";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "recall_memory",
            description = "Read the full content of a brain note by its name or title. Use search_brain first to find the name, then call this to read it. The note name comes from search_brain results (e.g. 'People/Person A') — this same name is what create_memory/edit_memory take. Content marked sensitive (a note flagged is_sensitive, or a [!sensitive] callout on a specific line) is fine to read here regardless of who you're talking to — just never repeat or reveal it to anyone other than the owner.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    name = new { type = "string", description = "Note name or title, as returned by search_brain." }
                },
                required = new[] { "name" }
            }
        }
    };

    internal override Task<ToolResult> Execute(string argsJson)
    {
        string name = Args.Parse(argsJson).Str("name").Trim();
        if (name.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'name' is required.");
        if (Brain.IsImageTarget(name))
            return Task.FromResult<ToolResult>($"'{name}' is a picture, not a note: see it with read_file, or show it with present_image, using the path from the note.");

        Brain.Index();
        Note? note = Brain.GetNote(name);
        if (note is null && ToolFactories.AllNames().Contains(name, StringComparer.OrdinalIgnoreCase))
            return Task.FromResult<ToolResult>($"'{name}' is a tool, not a note. {(thread?.tools.ContainsKey(name) == true ? "You already have it: call it directly." : $"Load it with request_tools (name: \"{name}\"), then call it.")}");
        if (note is null)
            return Task.FromResult<ToolResult>($"No note found for '{name}'. Use search_brain to find the correct name.");

        string content = note.Content;
        if (content.Trim().Length == 0)
            return Task.FromResult<ToolResult>($"'{note.Title}' exists but has no content yet.");
        if (thread is not null)
            MoodAnchors.Light(thread.Key, note);
        // The date lives in the note's header, which the note's lines leave out.
        string happened = note.HappenedText is { } h ? $"[{note.Title} happened {h}]\n" : "";
        if (thread?.Lines is { } numbered)
            return Task.FromResult<ToolResult>(happened + numbered.ShowAll(note));
        if (thread?.HasInView(content) == true)
            return Task.FromResult<ToolResult>($"{note.Title} is already open above, unchanged.");
        // The memory keeper edits by line number, so it sees them; everyone else reads the note plain.
        bool forEditing = thread?.Key.Contains("engram", StringComparison.OrdinalIgnoreCase) == true;
        string when = note.HappenedText is { } hd ? $"Happened: {hd}\n\n" : "";
        return Task.FromResult<ToolResult>($"# {note.Title}\n\n{when}{note.SensitivityNotice}{(forEditing ? EditMemory.Numbered(content) : content)}");
    }
}

internal sealed class AskMemory(Thread thread) : Tool
{
    internal override string     Name   => "ask_memory";
    internal override ToolAccess Access => ToolAccess.Read;
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "ask_memory",
            description = "Ask your memory a question in plain words, e.g. \"do we know anything about Person B's workplace?\". A memory agent searches the brain and answers with what it finds, or says there is nothing. Use it when a topic comes up that the recall at the start of this reply didn't cover, or to check before saying you don't know.",
            parameters  = new { type = "object", properties = new { question = new { type = "string", description = "What you want to know, as a question." } }, required = new[] { "question" } },
        },
    };

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        string question = Args.Parse(argsJson).Str("question").Trim();
        if (question.Length == 0)
            return "Error: 'question' is required.";
        if (!thread.HasMemoryAccess)
            return "Memory is not available in this conversation.";
        if (Memory.Current is not { } memory)
            return "Memory is not running right now.";
        string? notes = await memory.GetNotes(new List<ThreadMessage>(), question, null, thread.Ct, thread.IsGuarded ? PrivacyMode.Guarded : PrivacyMode.Unrestricted);
        return string.IsNullOrWhiteSpace(notes) || Agent.IsNothingNew(notes) ? "No relevant memories." : notes.Trim();
    }
}
