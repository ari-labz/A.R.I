using System.Text.Json;
using ARI.BrainVault;

namespace ARI.LLM;

// Edits an existing brain note through Brain.PatchNote — a targeted old_string/new_string replace
// (same contract as Claude Code's own Edit tool), never a whole-note retype. Use create_memory if the
// note is new.
internal sealed class EditMemory : Tool
{
    // Scope guard for a batched sweep — confines edits to the notes it already resolved. Null (the
    // ToolFactories default) means unrestricted.
    private readonly IReadOnlyCollection<string>? allowedNames;
    private readonly IReadOnlyCollection<string>? allowedPrefixes;
    private readonly Thread? thread;
    private readonly string? conversationKey;
    internal EditMemory(IReadOnlyCollection<string>? allowedNames = null, IReadOnlyCollection<string>? allowedPrefixes = null, Thread? thread = null, string? conversationKey = null)
    {
        this.thread = thread;
        this.conversationKey = conversationKey;
        this.allowedNames = allowedNames;
        this.allowedPrefixes = allowedPrefixes;
    }

    internal override string Name => "edit_memory";

    internal override object Schema => new
    {
        type     = "function",
        function = new
        {
            name        = "edit_memory",
            description = "Change lines of an existing brain note by the line numbers recall_memory shows: start_line, end_line, new_string replaces those lines (empty new_string deletes them); insert_after, new_string adds lines after that line (0 = at the top) without replacing any. The result shows the note again with fresh line numbers: use those for your next edit, never numbers from before it. (old_string, an exact unique piece of the text, still works when you have no line numbers.) When a fact that was true has changed (a new job, a plan dropped, a different favourite), don't erase it: write the new fact and keep the old as \"(previously: <old>, until <date>)\" on the same line, so the change stays findable. A fact that was simply wrong is replaced. Optionally rename the note, retype it, or change its alias/keyword/sensitivity fields in the same call — omitted fields are left as they are. Fails with guidance if old_string isn't found, matches more than once, or the note doesn't exist. To keep a picture from this conversation, write ![[its exact file name]] in the text with a line under it saying what it shows: the picture is copied into the brain, and that line is how it is found later. Commits to the brain git repo immediately.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    name           = new { type = "string", description = "Existing note's current name/path, as returned by search_brain or recall_memory." },
                    start_line     = new { type = "integer", description = "First line to replace (1-based, as recall_memory numbers it)." },
                    end_line       = new { type = "integer", description = "Last line to replace (1-based, inclusive). Equal to start_line for one line." },
                    insert_after   = new { type = "integer", description = "Add new_string after this line, replacing nothing (0 = before the first line)." },
                    old_string     = new { type = "string", description = "Fallback only, when you have no line numbers: exact text that appears once in the note." },
                    new_string     = new { type = "string", description = "Text to replace old_string with. Empty string deletes old_string outright." },
                    aliases        = new { type = "array", items = new { type = "string" }, description = "Full replacement alias list. Omit to keep the note's existing aliases." },
                    new_name       = new { type = "string", description = "Rename the note to this name/path. Old title becomes an alias; references are repointed automatically." },
                    type           = new { type = "string", description = "Node type, e.g. 'hub', 'person', 'project'. Omit to leave unchanged." },
                    keywords       = new { type = "array", items = new { type = "string" }, description = "Full replacement keyword list. Omit to leave unchanged. Keywords starting with # are mood anchors: the mood or context the note belongs to, e.g. #intimate, #work, #late-night. In a conversation where a mood is active, notes sharing it come up first." },
                    is_sensitive   = new { type = "boolean", description = "True if the note is entirely about a user's private life. For a note that's mostly ordinary with just one sensitive line or section, leave this unchanged and mark that span with a `> [!sensitive]` callout in new_string instead. Omit to leave unchanged." },
                    happened       = new { type = "string", description = "When the thing this note is about took place, if it's an event or a dated fact: 2026-03-14, 2026-03 for a whole month, or 2026-03-01..2026-03-14. Use the message timestamps to work out dates like \"yesterday\". Not the day you learned it. Omit when it has no date." },
                    commit_message = new { type = "string", description = "One-line summary of what changed and why (e.g. 'Add job change — confirmed new role starts next month')." }
                },
                required = new[] { "name", "new_string", "commit_message" }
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
            if (doc.RootElement.TryGetProperty("name", out JsonElement n) && n.GetString() is { Length: > 0 } name)
            {
                if (Brain.GetNote(name) is null)
                    return $"[Blocked] No note named '{name}' found. Use search_brain to find the correct name, or create_memory if it doesn't exist yet.";

                if (allowedNames is not null || allowedPrefixes is not null)
                {
                    bool ok = (allowedNames?.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) ?? false)
                           || (allowedPrefixes?.Any(pre => name.StartsWith(pre, StringComparison.OrdinalIgnoreCase)) ?? false);
                    if (!ok)
                    {
                        List<string> allowed = new(allowedNames ?? Array.Empty<string>());
                        if (allowedPrefixes is not null)
                            allowed.AddRange(allowedPrefixes.Select(pre => $"{pre}*"));
                        return $"[Blocked] This call may only edit one of: {string.Join(", ", allowed)}.";
                    }
                }
            }
        }
        catch { }
        return null;
    }

    internal override Task<ToolResult> Execute(string argsJson)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(argsJson).RootElement; }
        catch { return Task.FromResult<ToolResult>("Error: could not parse arguments."); }

        string name           = root.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
        string oldString      = root.TryGetProperty("old_string", out JsonElement os) ? os.GetString() ?? "" : "";
        string? givenText     = EditText.New(root);
        string newString      = givenText ?? "";
        string commitMessage  = root.TryGetProperty("commit_message", out JsonElement cm) ? cm.GetString() ?? "" : "";
        string? newName       = root.TryGetProperty("new_name", out JsonElement nn) && nn.ValueKind == JsonValueKind.String ? nn.GetString() : null;
        string? type          = root.TryGetProperty("type", out JsonElement ty) && ty.ValueKind == JsonValueKind.String ? ty.GetString() : null;
        bool? isSensitive     = root.TryGetProperty("is_sensitive", out JsonElement isv) && isv.ValueKind is JsonValueKind.True or JsonValueKind.False ? isv.GetBoolean() : null;
        bool aliasesGiven     = root.TryGetProperty("aliases", out JsonElement al) && al.ValueKind == JsonValueKind.Array;
        bool keywordsGiven    = root.TryGetProperty("keywords", out JsonElement kw) && kw.ValueKind == JsonValueKind.Array;
        List<string>? aliases = aliasesGiven ? al.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList() : null;
        List<string>? keywords = keywordsGiven ? kw.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList() : null;

        if (name.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'name' is required.");
        if (commitMessage.Length == 0)
            return Task.FromResult<ToolResult>("Error: 'commit_message' is required.");
        // Missing text must never be read as "delete these lines": a memory would be lost without anyone asking for it.
        bool changesText = oldString.Length > 0 || root.TryGetProperty("start_line", out _) || root.TryGetProperty("insert_after", out _);
        if (changesText && givenText is null)
            return Task.FromResult<ToolResult>("Error: new_string is missing, so nothing was changed. Send the replacement text as new_string; to delete the text, send an empty new_string.");
        List<string> pictures = new();
        if (BrainImages.Keep(thread, conversationKey, ref newString, pictures) is { } problem)
            return Task.FromResult<ToolResult>(problem);
        Task<ToolResult> Fail(string why)
        {
            BrainImages.Discard(pictures);
            return Task.FromResult<ToolResult>(why);
        }
        // Line numbers become the exact text they cover (widened until it is unique), so the one PatchNote path does the edit.
        // Copying text back verbatim was where a local model failed: whitespace, nested quotes, a line it misremembered.
        int? startLine = root.TryGetProperty("start_line", out JsonElement sl) && sl.TryGetInt32(out int sv) ? sv : null;
        int? endLine   = root.TryGetProperty("end_line", out JsonElement el) && el.TryGetInt32(out int ev) ? ev : null;
        int? insertAfter = root.TryGetProperty("insert_after", out JsonElement ia) && ia.TryGetInt32(out int iv) ? iv : null;
        bool byLines = startLine is not null || insertAfter is not null;
        if (byLines && Brain.GetNote(name) is { } target)
        {
            string[] lines = target.Content.Replace("\r\n", "\n").Split('\n');
            // Every line edit is "these lines become these": an insert after N rewrites line N as itself plus the new
            // lines; an insert at the top rewrites line 1 as the new lines plus itself.
            int a, b;
            List<string> replacement = newString.Length == 0 ? new() : newString.Replace("\r\n", "\n").Split('\n').ToList();
            if (insertAfter is { } after)
            {
                if (after < 0 || after > lines.Length)
                    return Fail($"Error: insert_after must be between 0 and {lines.Length}.");
                (a, b) = after == 0 ? (1, 1) : (after, after);
                replacement = after == 0 ? [.. replacement, lines[0]] : [lines[after - 1], .. replacement];
            }
            else
            {
                (a, b) = (startLine!.Value, endLine ?? startLine.Value);
                if (a < 1 || b < a || b > lines.Length)
                    return Fail($"Error: lines {a}-{b} aren't in this note (it has {lines.Length} lines).");
            }
            // Matched with at least one real neighbouring line, then widened until the text occurs once: a blank or
            // repeated line on its own matches all over the note.
            string body = string.Join("\n", lines);
            int lo = a - 1, hi = b - 1;
            if (lo > 0) lo--; else if (hi < lines.Length - 1) hi++;
            string Old() => string.Join("\n", lines[lo..(hi + 1)]);
            while (Occurrences(body, Old()) > 1 && (lo > 0 || hi < lines.Length - 1))
            {
                if (lo > 0) lo--;
                if (Occurrences(body, Old()) > 1 && hi < lines.Length - 1) hi++;
            }
            oldString = Old();
            newString = string.Join("\n", lines[lo..(a - 1)].Concat(replacement).Concat(lines[b..(hi + 1)]));
        }
        if (oldString.Length == 0)
            return Fail("Error: give start_line and end_line (or insert_after) from recall_memory's numbered lines.");

        Note existing = Brain.GetNote(name)!;
        string oldPath = existing.Path;
        DateTime? lastWritten = existing.UpdatedUtc;

        Note note;
        List<string> repointed = new();
        try { note = Brain.PatchNote(name, oldString, newString, aliases, newName, type, keywords, isSensitive, repointed); }
        catch (Exception ex) { return Fail($"Failed to edit note: {ex.Message}"); }

        string? happened = root.TryGetProperty("happened", out JsonElement hp) && hp.ValueKind == JsonValueKind.String ? hp.GetString() : null;
        string dateNote = Brain.Stamp(note.Name, lastWritten, happened) ? "" : $"\n'happened' wasn't a date I could read ({happened}); use 2026-03-14, 2026-03 or 2026-03-01..2026-03-14.";
        note = Brain.GetNote(note.Name) ?? note;
        // A rename also repoints [[oldTitle]] in every referrer — stage those too, not just the note.
        List<string> touched = new(pictures) { note.Path };
        if (note.Path != oldPath)
            touched.Add(oldPath);
        touched.AddRange(repointed);
        string commitResult = BrainGit.Commit(Brain.VaultRoot, commitMessage, touched.ToArray());
        string after2 = byLines ? $"\nThe note now reads (line numbers have changed; use these):\n{Numbered(note.Content)}" : "";
        return Task.FromResult<ToolResult>($"Updated '{note.Title}' at {note.Path}.\n{commitResult}{dateNote}{after2}");
    }

    private static int Occurrences(string body, string part)
    {
        int count = 0, at = 0;
        while (part.Length > 0 && (at = body.IndexOf(part, at, StringComparison.Ordinal)) >= 0) { count++; at += part.Length; }
        return count;
    }

    internal static string Numbered(string content)
    {
        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        return string.Join("\n", lines.Select((l, i) => $"{i + 1}| {l}"));
    }
}
