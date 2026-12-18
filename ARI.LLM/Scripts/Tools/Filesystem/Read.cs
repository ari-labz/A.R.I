using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ARI.LLM;

internal class Read : Tool
{
    protected readonly FileSystem fs;
    internal Read(FileSystem fs) => this.fs = fs;

    // A decoded document can't be line-windowed by fs.Read.
    private const int MAX_TEXT_CHARS = 60000;
    private const int MAX_IMAGE_BYTES = 20 * 1024 * 1024;

    internal override string     Name   => "read_file";
    internal override ToolAccess Access => ToolAccess.Read;

    internal override object Schema => new
    {
        type     = "function",
        function = new
        {
            name        = "read_file",
            description = "Read a file; the right reader is picked for you. Text and code: by lines, up to 100 per call (start_line, end_line; preview_file shows a code file's outline first). PDF, Word, PowerPoint, Excel: a path alone gives the size and opening, then use pages, find, or sheet and range. Images (a path or URL) are shown to you; .ipynb gives its cells. Each read ends with a coverage note: to review or summarise a file, keep reading until it says the whole file is covered. Never open documents with the shell.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    path       = new { type = "string",  description = "Path to the file relative to the project root." },
                    start_line = new { type = "integer", description = "First line to return (1-indexed, inclusive). Use this whenever you know roughly where the content is." },
                    end_line   = new { type = "integer", description = "Last line to return (1-indexed, inclusive). Pair with start_line — read a window, not the whole file." },
                    pages      = new { type = "string",  description = "Documents only: which pages, slides or sections, e.g. \"5\", \"5-8\" or \"1-3,9\"." },
                    find       = new { type = "string",  description = "Documents only: search the whole document for this text and list where it appears." },
                    sheet      = new { type = "string",  description = "Excel only: the sheet name." },
                    range      = new { type = "string",  description = "Excel only: cells to read, e.g. A1:F50. Needs sheet." }
                },
                required   = new[] { "path" }
            }
        }
    };

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        string path = ExtractPath(argsJson);

        if (IsUrl(path))
            return await ReadWeb(path);

        // Shell can already read outside the project, so read_file can too, with the same OK from the owner.
        if (fs is ServerFileSystem && fs.WriteTarget(path) is null && path.Length > 0)
            return await ReadOutside(path, argsJson);

        if (DocumentReader.Extensions.Contains(Extension(path)) || await SniffsAsDocument(path))
            return await new ReadDocument(fs).Execute(argsJson);

        // Saying which tool can show it beats handing back garbage.
        if (OtherReader(Extension(path)) is { } other)
            return other;

        Read? decoder = For(path, fs);

        // Plain text takes the windowed, preview-gated path on both backends.
        if (decoder is null)
        {
            string text = await fs.Read(argsJson);
            if (!text.StartsWith("[Error", StringComparison.OrdinalIgnoreCase))
                fs.MarkRead(argsJson);
            return text;
        }

        try
        {
            byte[] raw = await fs.ReadBytes(path);
            return decoder.Decode(raw, path);
        }
        catch (NotSupportedException)
        {
            return $"[Error: this project's filesystem can't read raw bytes, so .{Extension(path)} files can't be decoded here.]";
        }
        catch (Exception ex)
        {
            return $"[Error reading {path}: {ex.Message}]";
        }
    }

    private async Task<ToolResult> ReadOutside(string path, string argsJson)
    {
        if (Owner is null || !Owner.IsAdminChat)
            return "[Error: only the owner, chatting in the app, can read files outside the project.]";
        string full = Path.GetFullPath(path.StartsWith('~') ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.TrimStart('~', '/')) : path);
        string folder = Path.GetDirectoryName(full) ?? full;
        if (await ShellGate.Approve(Owner, "Read a file outside the project", full, allowListed: false, codeKey: "read " + (folder.Length > 90 ? "…" + folder[^89..] : folder)) is { } refusal)
            return refusal;
        // Read through a view rooted at the file's folder, so windows, documents and images all work as usual.
        ServerFileSystem outside = new(folder, CancellationToken.None, snapshotSource: () => Owner.Snapshots);
        string inner = JsonSerializer.Serialize(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argsJson)!
            .ToDictionary(kv => kv.Key, kv => kv.Key == "path" ? JsonSerializer.SerializeToElement(Path.GetFileName(full)) : kv.Value));
        return await new Read(outside).Execute(inner);
    }

    private static string? OtherReader(string ext) => ext switch
    {
        "glb" or "gltf" or "obj" or "stl" or "fbx" or "blend" => "This is a 3D model, which read_file can't show. Use preview_model (in visual_tools) to see it from several angles, with its triangle count and size.",
        "wav" or "mp3" or "m4a" or "flac" or "ogg" or "aac" => "This is a sound file, which read_file can't play. Use audio_look (the ffmpeg plugin) to see its waveform, spectrogram, loudness and silences.",
        "mp4" or "mov" or "mkv" or "webm" or "avi" => "This is a video, which read_file can't play. Use video_info and video_frames (the ffmpeg plugin) to see what's in it.",
        _ => null,
    };

    private static readonly HttpClient Http = new();

    // A file saved without its extension is sniffed by content.
    private async Task<bool> SniffsAsDocument(string path)
    {
        string ext = Extension(path);
        if (ext.Length > 0 && ext is not ("dat" or "bin" or "tmp" or "download" or "file"))
            return false;
        try { return DocumentKind(await fs.ReadBytes(path)) is not null; } catch { return false; }
    }

    internal static string? DocumentKind(byte[] raw)
    {
        if (raw.Length > 4 && raw[0] == '%' && raw[1] == 'P' && raw[2] == 'D' && raw[3] == 'F')
            return "pdf";
        if (raw.Length < 4 || raw[0] != 'P' || raw[1] != 'K')
            return null;
        try
        {
            using System.IO.Compression.ZipArchive z = new(new MemoryStream(raw));
            if (z.GetEntry("word/document.xml") is not null)
                return "docx";
            if (z.GetEntry("xl/workbook.xml") is not null)
                return "xlsx";
            if (z.GetEntry("ppt/presentation.xml") is not null)
                return "pptx";
        }
        catch { }
        return null;
    }

    private static bool IsUrl(string path)
        => path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    // Fetched into memory and never written to disk.
    private async Task<ToolResult> ReadWeb(string url)
    {
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("ARI");
            using HttpResponseMessage res = await Http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
                return $"[Error: {(int)res.StatusCode} fetching {url}.]";

            string contentType = res.Content.Headers.ContentType?.MediaType ?? "";
            byte[] bytes       = await res.Content.ReadAsByteArrayAsync();

            if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                return ReadImage.Image(bytes, contentType);

            // fetch_page is the better tool for a full page.
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) { return $"[Error fetching {url}: {ex.Message}]"; }
    }

    protected virtual ToolResult Decode(byte[] raw, string path) => Encoding.UTF8.GetString(raw);

    internal override ToolResult PostRun(Thread thread, string argsJson, ToolResult result)
    {
        if (result.Kind == ToolResult.ContentKind.Image)
            return result.Bytes.Length > MAX_IMAGE_BYTES
                ? $"[Error: image is {result.Bytes.Length / (1024 * 1024)}MB — too large to hand to the vision model. Ask for a smaller or downscaled copy.]"
                : result;

        if (result.Text.Length > MAX_TEXT_CHARS)
            return ToolResult.AsText(result.Text[..MAX_TEXT_CHARS] + $"\n[Truncated at {MAX_TEXT_CHARS} chars — this file is large; read a narrower part.]");
        return CoverageNote(thread, result);
    }

    // So every read can say what is still unread.
    private static readonly ConditionalWeakTable<Thread, ConcurrentDictionary<string, List<(int Start, int End)>>> Covered = new();
    private static readonly Regex fileHeader = new(@"^\[file: ""(?<path>[^""]+)"" (?:lines (?<s>\d+)-(?<e>\d+) of (?<n>\d+)|\((?<n2>\d+) lines\))\]", RegexOptions.Compiled);

    private static ToolResult CoverageNote(Thread thread, ToolResult result)
    {
        if (result.Kind != ToolResult.ContentKind.Text)
            return result;
        Match m = fileHeader.Match(result.Text);
        if (!m.Success)
            return result;
        int total = int.Parse(m.Groups["n"].Success ? m.Groups["n"].Value : m.Groups["n2"].Value);
        int start = m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 1;
        int end   = m.Groups["e"].Success ? int.Parse(m.Groups["e"].Value) : total;
        if (total <= 0)
            return result;

        string path = m.Groups["path"].Value;
        List<(int Start, int End)> ranges = Covered.GetOrCreateValue(thread).GetOrAdd(path, _ => new());
        int read, firstGap;
        lock (ranges)
        {
            ranges.Add((start, end));
            ranges.Sort();
            List<(int Start, int End)> merged = new();
            foreach ((int a, int b) in ranges)
            {
                if (merged.Count > 0 && a <= merged[^1].End + 1)
                    merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, b));
                else
                    merged.Add((a, b));
            }
            ranges.Clear();
            ranges.AddRange(merged);
            read     = merged.Sum(r => r.End - r.Start + 1);
            firstGap = merged[0].Start > 1 ? 1 : merged[0].End + 1;
        }
        string note = read >= total
            ? $"\n[Coverage: you have now read all {total} lines of {path}.]"
            : $"\n[Coverage: you have read {read} of {total} lines of {path} ({read * 100 / total}%). Not read yet: from line {firstGap}. If you are reviewing or summarising this file, keep reading before you answer.]";
        return ToolResult.AsText(result.Text + note);
    }

    private static Read? For(string path, FileSystem fs) => Extension(path) switch
    {
        "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp" => new ReadImage(fs),
        "ipynb"                                              => new ReadNotebook(fs),
        "pdf" or "docx" or "pptx" or "xlsx"                  => new ReadOffice(fs),
        _                                                    => null
    };

    protected static string Extension(string path) => Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

    private static string ExtractPath(string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            return (doc.RootElement.TryGetProperty("path", out JsonElement p) ? p.GetString() : null)?.Trim('"', '\'', ' ') ?? "";
        }
        catch { return ""; }
    }

    // Shared by every read_file backend.
    internal const int WINDOW_LINES = 100;

    internal static (int Start, int End) ExtractRange(string argsJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            JsonElement root = doc.RootElement;
            int start = root.TryGetProperty("start_line", out JsonElement se) && TryGetLineArg(se, out int s) && s > 0 ? s : 1;
            int end   = root.TryGetProperty("end_line",   out JsonElement ee) && TryGetLineArg(ee, out int e) && e > 0 ? e : int.MaxValue;
            return (start, Math.Max(start, end));
        }
        catch { return (1, int.MaxValue); }
    }

    internal static string? CheckWindow(string argsJson, string path, int totalLines, bool previewed)
    {
        (int start, int end) = ExtractRange(argsJson);

        // Unranged.
        if (start == 1 && end == int.MaxValue)
        {
            // A whole small file is fine.
            if (totalLines > 0 && totalLines <= WINDOW_LINES)
                return null;
            // The preview gate answers instead.
            if (!previewed)
                return null;
            string size = totalLines > 0 ? $"{path} has {totalLines} lines. " : "";
            return $"[Read window] read_file returns at most {WINDOW_LINES} lines per call — pick a range. {size}" +
                   $"Use the preview outline or search_files to target the right section, then read it with " +
                   $"start_line/end_line. To cover a longer stretch, read consecutive {WINDOW_LINES}-line windows " +
                   $"(e.g. 1-{WINDOW_LINES}, then {WINDOW_LINES + 1}-{WINDOW_LINES * 2}) — they stack in your context as one continuous view.";
        }

        int effectiveEnd = totalLines > 0 ? Math.Min(end, totalLines) : end;
        if (effectiveEnd - start + 1 <= WINDOW_LINES)
            return null;
        string reqEnd = end == int.MaxValue ? "the end" : end.ToString();
        return $"[Read window] read_file returns at most {WINDOW_LINES} lines per call — you asked for lines " +
               $"{start} to {reqEnd}. Read {start}-{start + WINDOW_LINES - 1} now, then continue with " +
               $"start_line={start + WINDOW_LINES} if you need the next section — consecutive windows stack " +
               $"in your context as one continuous view.";
    }

    // Models write line numbers as quoted strings under the text protocol.
    private static bool TryGetLineArg(JsonElement el, out int value)
    {
        if (el.ValueKind == JsonValueKind.Number)
            return el.TryGetInt32(out value);
        if (el.ValueKind == JsonValueKind.String)
            return int.TryParse(el.GetString()?.Trim('"', '\'', ' '), out value);
        value = 0;
        return false;
    }

    internal override Func<string, string>? Display => args =>
    {
        try
        {
            using JsonDocument doc     = JsonDocument.Parse(args);
            string             relPath = doc.RootElement.GetProperty("path").GetString() ?? string.Empty;
            string             safe    = Path.GetFileName(relPath).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

            string suffix = "";
            if (doc.RootElement.TryGetProperty("start_line", out JsonElement s) &&
                doc.RootElement.TryGetProperty("end_line",   out JsonElement e) &&
                TryGetLineArg(s, out int sl) && TryGetLineArg(e, out int el))
                suffix = $" ({sl}–{el})";

            return $"<!--ari-tool-start:read_file:{safe.Replace("--", "&#45;&#45;")}{suffix}-->";
        }
        catch { return "<!--ari-tool-start:read_file:file-->"; }
    };
}
