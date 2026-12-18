using System.Text.Json;
using ARI.BrainVault;

namespace ARI.LLM;

// Never a raw file write, so the index and git history stay right.
internal sealed class CreateMemory(Thread? thread = null, string? conversationKey = null) : Tool
{
    internal override string Name => "create_memory";

    internal override object Schema => new
    {
        type     = "function",
        function = new
        {
            name        = "create_memory",
            description = "Create a new note in Ari's brain. Fails with guidance if the note already exists — use edit_memory to change an existing one. To keep a picture from this conversation, write ![[its exact file name]] in the text with a line under it saying what it shows: the picture is copied into the brain, and that line is how it is found later. Commits to the brain git repo immediately.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    name           = new { type = "string", description = "Note name/path, e.g. 'People/Person A'. Information about a user's private life is not a separate path — it lives on the ordinary note, flagged with is_sensitive below." },
                    content        = new { type = "string", description = "The note BODY ONLY — dense linked prose, starting directly with the text. Do NOT include a YAML frontmatter block (a '---' fenced section) and do NOT include a '# Title' heading — the title comes from `name` and frontmatter is generated automatically from the type/keywords/is_sensitive/aliases parameters below. Writing them again here corrupts the file." },
                    aliases        = new { type = "array", items = new { type = "string" }, description = "Alternate names this note should also be found under." },
                    type           = new { type = "string", description = "Node type, e.g. 'hub', 'person', 'project'. Omit for a plain leaf note." },
                    keywords       = new { type = "array", items = new { type = "string" }, description = "Search keywords beyond the title/aliases. Keywords starting with # are mood anchors: the mood or context the note belongs to, e.g. #intimate, #work, #late-night. In a conversation where a mood is active, notes sharing it come up first." },
                    is_sensitive   = new { type = "boolean", description = "True if the note is entirely about a user's private life. For a note that's mostly ordinary with just one sensitive line or section, leave this false and mark that span with a `> [!sensitive]` callout in content instead." },
                    happened       = new { type = "string", description = "When the thing this note is about took place, if it's an event or a dated fact: 2026-03-14, 2026-03 for a whole month, or 2026-03-01..2026-03-14. Use the message timestamps to work out dates like \"yesterday\". Not the day you learned it. Omit when it has no date." },
                    commit_message = new { type = "string", description = "One-line summary of what this note captures and why it's being added now." },
                    @new           = new { type = "boolean", description = "Only when create_memory was refused because a note with a close name exists and this really is a different person or thing." },
                    different_event = new { type = "boolean", description = "Only for an event: true when an existing event it was matched with really is a different moment. Events are never duplicated; new detail goes on the existing event." }
                },
                required = new[] { "name", "content", "commit_message" }
            }
        }
    };

    internal override string? PreCheck(Thread thread, string argsJson)
    {
        if (!Brain.Ready)
            return "Brain is not available right now.";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.TryGetProperty("name", out JsonElement pn) && pn.GetString() is { } picked && (picked.Contains('(') || picked.Contains(')')))
                return "[Blocked] Note names are plain everyday names, with no brackets and no temporary or placeholder notes. Put the detail on the note it belongs to.";
            if (doc.RootElement.TryGetProperty("name", out JsonElement n) && n.GetString() is { Length: > 0 } name
                && Brain.GetNote(name) is not null)
                return $"[Blocked] A note named '{name}' already exists. Use edit_memory to change it instead of create_memory.";
            if (CloseExisting(doc.RootElement) is { Count: > 0 } close)
                return $"[Blocked] The brain already has a note with a close name: {string.Join(", ", close.Select(c => $"'{c}'"))}. " +
                       "If it's the same person or thing, read it and add to it with edit_memory (put this name in its aliases). " +
                       "Only if it really is something different, call create_memory again with new: true.";
            if (LooksLikeExistingEvent(doc.RootElement) is { } existing)
                return $"[Blocked] This looks like an event the brain already has: '{existing}'. An event is one slice in time and is never duplicated: read it with recall_memory and add the new detail with edit_memory. " +
                       "If it truly is a different moment, call create_memory again with different_event: true.";
        }
        catch { }
        return null;
    }

    // Variants like "Example App" and "Example-App-C-Sharp" are one thing; events have their own check below.
    private static List<string>? CloseExisting(JsonElement root)
    {
        if (root.TryGetProperty("new", out JsonElement fresh) && fresh.ValueKind == JsonValueKind.True)
            return null;
        string name = root.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
        string type = root.TryGetProperty("type", out JsonElement t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        if (name.Length == 0 || type.Equals(NoteTypes.EVENT, StringComparison.OrdinalIgnoreCase) || name.StartsWith("Events/", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Conversations/", StringComparison.OrdinalIgnoreCase))
            return null;
        return BrainNames.CloseTo(name).Take(3).ToList();
    }

    private static readonly HashSet<string> filler = new(StringComparer.OrdinalIgnoreCase) { "the", "a", "an", "and", "of", "to", "in", "on", "at", "for", "with", "from", "his", "her", "their", "up" };

    /// <summary>For a new event note: the name of an existing event whose title shares most of its words, or null.</summary>
    private static string? LooksLikeExistingEvent(JsonElement root)
    {
        string name = root.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
        string type = root.TryGetProperty("type", out JsonElement t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        bool isEvent = type.Equals(NoteTypes.EVENT, StringComparison.OrdinalIgnoreCase) || name.StartsWith("Events/", StringComparison.OrdinalIgnoreCase);
        if (!isEvent || (root.TryGetProperty("different_event", out JsonElement d) && d.ValueKind == JsonValueKind.True))
            return null;

        static HashSet<string> Words(string title) => System.Text.RegularExpressions.Regex.Split(title.ToLowerInvariant(), @"[^a-z0-9']+")
            .Select(w => w.TrimEnd('s')).Where(w => w.Length > 1 && !filler.Contains(w)).ToHashSet();
        string title = name.Contains('/') ? name[(name.LastIndexOf('/') + 1)..] : name;
        HashSet<string> mine = Words(title);
        if (mine.Count < 2)
            return null;
        foreach (SearchResult hit in Brain.Search(mine.ToList(), 15))
        {
            Note other = hit.Note;
            bool otherIsEvent = other.Name.StartsWith("Events/", StringComparison.OrdinalIgnoreCase) || string.Equals(other.Type, NoteTypes.EVENT, StringComparison.OrdinalIgnoreCase);
            if (!otherIsEvent)
                continue;
            HashSet<string> theirs = Words(other.Title);
            int shared = mine.Count(theirs.Contains);
            if (shared >= 2 && shared >= 0.6 * Math.Min(mine.Count, theirs.Count))
                return other.Name;
        }
        return null;
    }

    internal override Task<ToolResult> Execute(string argsJson)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(argsJson).RootElement; }
        catch { return Task.FromResult<ToolResult>("Error: could not parse arguments."); }

        string name          = root.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
        string content       = root.TryGetProperty("content", out JsonElement c) ? c.GetString() ?? "" : "";
        string commitMessage = root.TryGetProperty("commit_message", out JsonElement cm) ? cm.GetString() ?? "" : "";
        string? type         = root.TryGetProperty("type", out JsonElement ty) && ty.ValueKind == JsonValueKind.String ? ty.GetString() : null;
        bool? isSensitive    = root.TryGetProperty("is_sensitive", out JsonElement isv) && isv.ValueKind is JsonValueKind.True or JsonValueKind.False ? isv.GetBoolean() : null;
        List<string> aliases = root.TryGetProperty("aliases", out JsonElement al) && al.ValueKind == JsonValueKind.Array
            ? al.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList() : new();
        List<string> keywords = root.TryGetProperty("keywords", out JsonElement kw) && kw.ValueKind == JsonValueKind.Array
            ? kw.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList() : new();

        if (name.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'name' is required.");
        if (content.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'content' is required.");
        if (commitMessage.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'commit_message' is required.");

        content = Brain.StripAccidentalFrontmatter(content, name);
        if (content.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'content' is required.");
        if (string.IsNullOrWhiteSpace(type))
            type = FolderType(name);

        List<string> pictures = new();
        if (BrainImages.Keep(thread, conversationKey, ref content, pictures) is { } problem)
            return Task.FromResult<ToolResult>(problem);

        Note note;
        try { note = Brain.AddNote(name, content, aliases, type, keywords.Count > 0 ? keywords : null, isSensitive); }
        catch (Exception ex)
        {
            BrainImages.Discard(pictures);
            return Task.FromResult<ToolResult>($"Failed to create note: {ex.Message}");
        }

        string? happened = root.TryGetProperty("happened", out JsonElement hp) && hp.ValueKind == JsonValueKind.String ? hp.GetString() : null;
        string dateNote = Brain.Stamp(note.Name, null, happened) ? "" : $"\n'happened' wasn't a date I could read ({happened}); use 2026-03-14, 2026-03 or 2026-03-01..2026-03-14.";
        string commitResult = BrainGit.Commit(Brain.VaultRoot, commitMessage, [note.Path, .. pictures]);
        return Task.FromResult<ToolResult>($"Created '{note.Title}' at {note.Path}.\n{commitResult}{dateNote}");
    }

    // A note made without a type takes the one its folder implies, so the brain view and the rework can still tell what it is.
    private static string? FolderType(string name) => name.Split('/')[0].ToLowerInvariant() switch
    {
        "people" => name.Contains("'s ") ? "facet" : "person",
        "places" => "place", "events" => "event", "relationships" => "relationship", "topics" => "topic", "groups" => "group",
        _ => null,
    };
}
