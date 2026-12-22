using System.Text.Json;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;

namespace ARI.LLM;

internal sealed class EditFile : Tool
{
    private readonly FileSystem fs;
    private readonly IReadOnlyCollection<string>? allowedPaths;
    internal EditFile(FileSystem fs, IReadOnlyCollection<string>? allowedPaths = null)
    {
        this.fs = fs;
        this.allowedPaths = allowedPaths;
    }

    internal override string Name => "edit_file";

    internal override object Schema => new
    {
        type     = "function",
        function = new
        {
            name        = "edit_file",
            description = "Change part of a file you have read. Find and replace: old_string (the exact current text, matching one place only) and new_string; the safest way to change code, including whole methods. Or by the line numbers read_file shows. Replace: start_line, end_line, new_string (empty deletes). Insert without replacing anything: insert_after (0 = top) and new_string; use this to add code between lines, never replace a neighbouring line to squeeze code in. Change only the lines that differ and never retype unchanged code. Several changes at once: an edits array of those items, all against the file as you last read it. write_file is only for new files or whole rewrites.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    path         = new { type = "string",  description = "File path relative to project root." },
                    old_string   = new { type = "string",  description = "FIND mode: the exact text to replace, copied from the file with its indentation and no line numbers. It must match exactly one place. Omit the line fields when you use it." },
                    start_line   = new { type = "integer", description = "REPLACE mode: first line to replace (1-based inclusive, exactly as shown by read_file/search_files). Omit when inserting." },
                    end_line     = new { type = "integer", description = "REPLACE mode: last line to replace (1-based inclusive). Equals start_line for a single-line change — the common case. Omit when inserting." },
                    insert_after = new { type = "integer", description = "INSERT mode: add new_string on its own line(s) immediately AFTER this 1-based line, replacing nothing (0 = insert at the top of the file). Use this to add new code between existing lines instead of replacing an anchor line." },
                    new_string   = new { type = "string",  description = "The new/replacement line(s) only — no read_file 'N|' prefix, no unchanged surrounding lines. In REPLACE mode it replaces start_line..end_line (empty deletes the range); in INSERT mode it is the text inserted after insert_after." },
                    edits        = new { type = "array",   items = new { type = "object", properties = new { old_string = new { type = "string" }, new_string = new { type = "string" }, start_line = new { type = "integer" }, end_line = new { type = "integer" }, insert_after = new { type = "integer" } }, required = new[] { "new_string" } }, description = "Several changes at once; each item is a find {old_string,new_string}, a replace {start_line,end_line,new_string} OR an insert {insert_after,new_string}, kept as narrow as possible. They resolve against the file as you last read it and apply together. Prefer many small items over one wide range." }
                },
                required = new[] { "path" }
            }
        }
    };

    internal override string? PreCheck(Thread thread, string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.TryGetProperty("path", out JsonElement p) && p.GetString() is { } path)
            {
                if (allowedPaths is not null && !allowedPaths.Any(a => PathScope.Matches(path, a)))
                    return $"[Blocked] This call may only edit one of: {string.Join(", ", allowedPaths)}.";
                if (!fs.WasRead(path))
                    return $"[Blocked] You must call read_file or preview_file on '{path}' before editing it. Read it first so you have the current line numbers.";
            }
        }
        catch { }
        return null;
    }

    // Built from the file before the edit, so the window shows the real change.
    private readonly ConcurrentDictionary<string, string> windows = new();

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        string? path = null;
        string? before = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            path   = doc.RootElement.TryGetProperty("path", out JsonElement p) ? p.GetString() : null;
            before = path is null ? null : Encoding.UTF8.GetString(await fs.ReadBytes(path));
        }
        catch { /* a file we can't read ahead just gets no window */ }

        ToolResult result = await fs.Edit(argsJson).AsMutationResult();

        if (path is not null && before is not null)
        {
            try { windows[argsJson] = EditWindow.Marker(path, before, Encoding.UTF8.GetString(await fs.ReadBytes(path))); }
            catch { }
        }
        return result;
    }

    internal override Func<string, string>? DisplayAfter => args => windows.TryRemove(args, out string? m) ? m : "";

    internal override Func<string, string>? Display => args =>
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(args);
            JsonElement root = doc.RootElement;
            string file = Path.GetFileName((root.GetProperty("path").GetString() ?? "").Trim()).Replace("--", "&#45;&#45;");
            (int added, int removed) = DiffCounts.Of(root);
            string diff = (added > 0 ? $"|+{added}" : "") + (removed > 0 ? $"|-{removed}" : "");
            return $"<!--ari-tool-start:edit_file:{file}{diff}-->";
        }
        catch { return "<!--ari-tool-start:edit_file:file-->"; }
    };
}

// Case-insensitive to match the file systems ARI runs on.
internal static class PathScope
{
    internal static string Norm(string p) => p.Replace('\\', '/').Trim('/', ' ');

    internal static bool Matches(string given, string allowed) =>
        string.Equals(Norm(given), Norm(allowed), StringComparison.OrdinalIgnoreCase);

    internal static bool MatchesPrefix(string given, string prefix) =>
        Norm(given).StartsWith(Norm(prefix), StringComparison.OrdinalIgnoreCase);
}

// Models trained on other harnesses sometimes say old_text/new_text; both spellings mean the same thing.
internal static class EditText
{
    internal static string? Old(JsonElement edit) => Read(edit, "old_string") ?? Read(edit, "old_text");
    internal static string? New(JsonElement edit) => Read(edit, "new_string") ?? Read(edit, "new_text");

    private static string? Read(JsonElement edit, string name) =>
        edit.ValueKind == JsonValueKind.Object && edit.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal static class DiffCounts
{
    internal static (int Added, int Removed) Of(JsonElement root, string contentProp = "new_string")
    {
        int added = 0, removed = 0;
        void One(JsonElement e)
        {
            if ((e.TryGetProperty(contentProp, out JsonElement ns) && ns.ValueKind == JsonValueKind.String ? ns.GetString() : EditText.New(e)) is { } s)
            {
                if (s.Length > 0)
                    added += s.Split('\n').Length;
            }
            if (EditText.Old(e) is { Length: > 0 } old)
            {
                removed += old.Split('\n').Length;
                return;
            }
            int sl = Line(e, "start_line"), el = Line(e, "end_line");
            if (sl > 0 && el >= sl)
                removed += el - sl + 1;
        }
        if (root.TryGetProperty("edits", out JsonElement edits) && edits.ValueKind == JsonValueKind.Array)
            foreach (JsonElement e in edits.EnumerateArray())
                One(e);
        else
            One(root);
        return (added, removed);
    }

    private static int Line(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out JsonElement v))
            return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n))
            return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int m))
            return m;
        return 0;
    }
}

internal static class EditWindow
{
    private const int MAX_LINES = 16, MaxLineChars = 200;

    internal static string Marker(string path, string before, string after)
    {
        string[] a = before.Length == 0 ? Array.Empty<string>() : before.Replace("\r\n", "\n").Split('\n'), b = after.Replace("\r\n", "\n").Split('\n');
        int p = 0;
        while (p < a.Length && p < b.Length && a[p] == b[p])
            p++;
        int s = 0;
        while (s < a.Length - p && s < b.Length - p && a[a.Length - 1 - s] == b[b.Length - 1 - s])
            s++;
        if (p == a.Length && p == b.Length)
            return "";

        string[] Cut(IEnumerable<string> lines) => lines.Take(MAX_LINES).Select(l => l.Length > MaxLineChars ? l[..MaxLineChars] + "…" : l).ToArray();
        var payload = new
        {
            f = Path.GetFileName(path.Replace('\\', '/')),
            p = path,
            l = p + 1,
            b = Cut(a[Math.Max(0, p - 2)..p]),
            o = Cut(a[p..(a.Length - s)]),
            n = Cut(b[p..(b.Length - s)]),
            a = Cut(a[(a.Length - s)..Math.Min(a.Length, a.Length - s + 2)]),
        };
        return "\n<!--ari-edit:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload))) + "-->";
    }
}
