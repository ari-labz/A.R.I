using ARI.Common;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace ARI.LLM;

// In AriConfig so a work session can be captured in full and a normal one costs nothing.
public sealed class RecordingConfig
{
    public bool Enabled { get; init; } = true;

    public bool IncludeFullRequests { get; init; } = true;

    public bool IncludeToolResults { get; init; } = true;

    // 0 keeps every log, since conversations can be rebuilt from them.
    public int RetentionDays { get; init; } = 0;
}

public static class SessionRecorder
{
    private static RecordingConfig config = new() { Enabled = false };
    private static string          processId = "";

    private static readonly ConcurrentDictionary<string, object> fileGates = new();
    private static readonly AsyncLocal<string?> ambientExchange = new();

    // So a note written after Prompt() has returned still finds its run.
    private const int RUN_CACHE_LIMIT = 512;
    private static readonly ConcurrentDictionary<string, Run> runsByThread = new();
    private static readonly ConcurrentQueue<string> runCacheOrder = new();

    private static bool Off => !config.Enabled;

    internal sealed class Run
    {
        internal required string Id { get; init; }
        internal required string ExchangeId { get; init; }
        internal required string RootThread { get; init; }
        internal required string Agent { get; init; }
        internal required string ThreadKey { get; init; }
        internal required string File { get; init; }

        private int seq;
        internal int NextSeq() => Interlocked.Increment(ref seq);

        // Lets each request name the exact index where it diverged.
        internal string[]? PreviousDigests;
    }

    /// ##########################
    ///     Lifecycle
    /// ##########################
    public static void Configure(RecordingConfig cfg)
    {
        config    = cfg;
        processId = Guid.NewGuid().ToString("N")[..8];

        if (Off)
        {
            Shared.Logger.LogInformation("[SessionRecorder] disabled.");
            return;
        }

        try
        {
            Directory.CreateDirectory(Paths.DTILogs);
            Directory.CreateDirectory(Paths.DreamLogs);
            Directory.CreateDirectory(Paths.ChatLogs);
            Prune(Paths.DTILogs);
            Prune(Paths.DreamLogs);
            Prune(Paths.ChatLogs);
            AppendIndex(new Dictionary<string, object?>
            {
                ["ts"]      = Stamp(),
                ["event"]   = "process_start",
                ["proc"]    = processId,
                ["devmode"] = Shared.DevMode,
            });
            Shared.Logger.LogInformation("[SessionRecorder] recording to {Path} (full requests: {Full}, retention: {Days}d)",
                Paths.DTILogs, config.IncludeFullRequests, config.RetentionDays);
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[SessionRecorder] failed to initialise: {Error}", ex.Message);
        }
    }

    private static void Prune(string logRoot)
    {
        if (config.RetentionDays <= 0)
            return;

        DateTime cutoff = DateTime.Today.AddDays(-config.RetentionDays);
        foreach (string dir in Directory.GetDirectories(logRoot))
        {
            if (DateTime.TryParse(Path.GetFileName(dir), out DateTime day) && day < cutoff)
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
    /// ##########################


    /// ##########################
    ///     Exchange scope
    /// ##########################
    // Every agent run started underneath shares its correlation id.
    internal static IDisposable? BeginExchange(string threadKey, string username, string prompt)
    {
        if (Off)
            return null;

        string  id       = Guid.NewGuid().ToString("N")[..12];
        string? previous = ambientExchange.Value;
        ambientExchange.Value = id;

        AppendIndex(new Dictionary<string, object?>
        {
            ["ts"]       = Stamp(),
            ["event"]    = "exchange_start",
            ["proc"]     = processId,
            ["exchange"] = id,
            ["thread"]   = threadKey,
            ["user"]     = username,
            ["prompt"]   = prompt,
        });

        return new Scope(previous);
    }

    private sealed class Scope(string? previous) : IDisposable
    {
        public void Dispose() => ambientExchange.Value = previous;
    }
    /// ##########################


    /// ##########################
    ///     Chat transcript
    /// ##########################
    internal static void ChatLine(Thread thread, string threadKey, string speaker, string text, IEnumerable<Attachment>? attachments = null, string? note = null)
    {
        if (Off || thread.Pipeline == ThreadPipeline.Dream)
            return;
        if (!thread.Internal)
            FailureSignals.OnUserLine(threadKey, speaker, text ?? "");

        try
        {
            string   body  = ChatLogText.Readable(text ?? "", speaker);
            string[] files = attachments?.Select(a => $"[attachment: {a.Name}]").ToArray() ?? [];
            if (body.Length == 0 && files.Length == 0)
                return;

            string who  = note is null ? speaker : $"{speaker} ({note})";
            string head = $"[{DateTime.Now:HH:mm:ss}] {who}:";
            StringBuilder entry = new(head);
            if (body.Length > 0)
                entry.Append(body.Contains('\n') ? "\n" : " ").Append(body);
            foreach (string f in files)
                entry.Append('\n').Append(f);
            entry.Append("\n\n");

            string file = Path.Combine(DayDir(Paths.ChatLogsForWriting), $"{Sanitize(threadKey)}.md");
            lock (fileGates.GetOrAdd(file, _ => new object()))
                File.AppendAllText(file, entry.ToString());
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[SessionRecorder] failed to write chat log for {Thread}: {Error}", threadKey, ex.Message);
        }
    }
    /// ##########################


    /// ##########################
    ///     Run lifecycle
    /// ##########################
    internal static Run? BeginRun(string agent, Thread thread, string prompt, int maxTokens, int thinkBudget, string? reasoningEffort = null)
    {
        if (Off)
            return null;

        try
        {
            string exchangeId = ambientExchange.Value ?? "solo-" + Guid.NewGuid().ToString("N")[..8];
            string rootThread = RootOf(thread);

            // Worker threads carry a per-call GUID key, so the agent prefix keeps them findable.
            string stem = thread.Internal ? $"{agent}_{thread.Key}" : thread.Key;
            string root = thread.Pipeline == ThreadPipeline.Dream ? Paths.DreamLogs : Paths.DTILogs;
            string file = Path.Combine(DayDir(root), $"{Sanitize(stem)}.jsonl");

            Run run = new()
            {
                Id         = Guid.NewGuid().ToString("N")[..8],
                ExchangeId = exchangeId,
                RootThread = rootThread,
                Agent      = agent,
                ThreadKey  = thread.Key,
                File       = file,
                PreviousDigests = runsByThread.TryGetValue(thread.Key, out Run? prior) ? prior.PreviousDigests : null,
            };

            AppendIndex(new Dictionary<string, object?>
            {
                ["ts"]       = Stamp(),
                ["event"]    = "run_start",
                ["proc"]     = processId,
                ["exchange"] = exchangeId,
                ["run"]      = run.Id,
                ["root"]     = rootThread,
                ["agent"]    = agent,
                ["thread"]   = thread.Key,
                ["file"]     = Path.GetFileName(file),
            });

            Write(run, "run_start", new Dictionary<string, object?>
            {
                ["proc"]         = processId,
                ["pipeline"]     = thread.Pipeline.ToString(),
                ["internal"]     = thread.Internal,
                ["label"]        = thread.Label,
                ["prompt"]       = prompt,
                ["max_tokens"]   = maxTokens,
                ["think_budget"] = thinkBudget,
                ["reasoning_effort"] = reasoningEffort,
            });

            Remember(run);
            return run;
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[SessionRecorder] failed to open run for {Agent}: {Error}", agent, ex.Message);
            return null;
        }
    }

    internal static void EndRun(Run? run, string? responseText, Exception? error = null)
    {
        if (run is not null) FailureSignals.OnEnd(run, responseText);
        WriteRunEnd(run, responseText, error);
    }

    private static void WriteRunEnd(Run? run, string? responseText, Exception? error) => Write(run, "run_end", new Dictionary<string, object?>
    {
        ["ok"]       = error is null,
        ["response"] = responseText,
        ["error"]    = error?.Message,
        ["error_type"] = error?.GetType().Name,
    });
    /// ##########################


    /// ##########################
    ///     Events
    /// ##########################
    internal static void Request(
        Run?          run,
        int           step,
        string        json,
        List<object>  messages,
        object[]?     toolSchemas,
        bool          dynamicInjected,
        int           maxTokens)
    {
        if (run is null || Off)
            return;
        FailureSignals.OnRequest(run, toolSchemas);

        try
        {
            string[] digests = new string[messages.Count];
            int[]    sizes   = new int[messages.Count];
            string[] roles   = new string[messages.Count];

            for (int i = 0; i < messages.Count; i++)
            {
                string body = JsonSerializer.Serialize(messages[i]);
                digests[i] = Digest(body);
                sizes[i]   = body.Length;
                roles[i]   = messages[i].GetType().GetProperty("role")?.GetValue(messages[i]) is MessageRole role ? role.Wire() : "?";
            }

            // A small local model re-reads the fixed part of every request.
            int systemChars = roles.Length > 0 && roles[0] == "system" ? sizes[0] : 0;
            int toolChars   = toolSchemas is null ? 0 : JsonSerializer.Serialize(toolSchemas).Length;
            // First request of the run.
            if (run.PreviousDigests is null)
                PromptBudget.Check(run.Agent, systemChars, toolChars, toolSchemas?.Length ?? 0);

            int? divergedAt = FirstDifference(run.PreviousDigests, digests);
            run.PreviousDigests = digests;

            Dictionary<string, object?> payload = new()
            {
                ["step"]             = step,
                ["max_tokens"]       = maxTokens,
                ["dynamic_injected"] = dynamicInjected,
                ["tools"]            = toolSchemas is null ? null : ToolNames(toolSchemas),
                ["bytes"]            = json.Length,
                ["system_tokens"]    = systemChars / 4,
                ["tool_schema_tokens"] = toolChars / 4,
                ["msg_count"]        = messages.Count,
                ["msg_roles"]        = roles,
                ["msg_sizes"]        = sizes,
                ["msg_digests"]      = digests,
                // So the cost of a prefix change is visible.
                ["prefix_diverged_at"] = divergedAt,
            };

            if (config.IncludeFullRequests)
            {
                using JsonDocument doc = JsonDocument.Parse(RequestCopy.WithoutPictures(json));
                payload["body"] = doc.RootElement.Clone();
            }

            Write(run, "request", payload);
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[SessionRecorder] failed to record request: {Error}", ex.Message);
        }
    }

    internal static void Response(
        Run?     run,
        int      step,
        string?  text,
        string?  reasoning,
        string?  finishReason,
        int      promptTokens,
        int      prefilledTokens,
        int      completionTokens,
        double   prefillSeconds,
        double   thinkingSeconds,
        double   typingSeconds,
        double   prefillTokPerSec,
        IEnumerable<string> pendingToolCalls)
    {
        List<string> calls = pendingToolCalls.ToList();
        if (run is not null) FailureSignals.OnResponse(run, step, reasoning, calls);
        WriteResponse(run, step, text, reasoning, finishReason, promptTokens, prefilledTokens, completionTokens, prefillSeconds, thinkingSeconds, typingSeconds, prefillTokPerSec, calls);
    }

    private static void WriteResponse(Run? run, int step, string? text, string? reasoning, string? finishReason, int promptTokens, int prefilledTokens,
        int completionTokens, double prefillSeconds, double thinkingSeconds, double typingSeconds, double prefillTokPerSec,
        IEnumerable<string> pendingToolCalls) => Write(run, "response", new Dictionary<string, object?>
    {
        ["step"]          = step,
        ["finish_reason"] = finishReason,
        ["text"]          = text,
        ["reasoning"]     = reasoning,
        ["tool_calls"]    = pendingToolCalls.ToArray(),
        ["usage"] = new Dictionary<string, object?>
        {
            ["prompt"]     = promptTokens,
            // prompt minus prefilled was served from the KV cache.
            ["prefilled"]  = prefilledTokens,
            ["completion"] = completionTokens,
        },
        ["timings"] = new Dictionary<string, object?>
        {
            ["prefill_s"]     = Round(prefillSeconds),
            ["thinking_s"]    = Round(thinkingSeconds),
            ["typing_s"]      = Round(typingSeconds),
            ["prefill_tok_s"] = Round(prefillTokPerSec),
        },
    });

    internal static void ToolCall(Run? run, int step, string callId, string name, string argsJson)
    {
        if (run is not null) FailureSignals.OnToolCall(run, name);
        WriteToolCall(run, step, callId, name, argsJson);
    }

    private static void WriteToolCall(Run? run, int step, string callId, string name, string argsJson) => Write(run, "tool_call", new Dictionary<string, object?>
    {
        ["step"]    = step,
        ["call_id"] = callId,
        ["name"]    = name,
        ["args"]    = argsJson,
    });

    internal static void ToolResult(Run? run, int step, string callId, string name, string result)
    {
        if (run is not null) FailureSignals.OnToolResult(run, name, result);
        WriteToolResult(run, step, callId, name, result);
    }

    private static void WriteToolResult(Run? run, int step, string callId, string name, string result) => Write(run, "tool_result", new Dictionary<string, object?>
    {
        ["step"]    = step,
        ["call_id"] = callId,
        ["name"]    = name,
        ["chars"]   = result.Length,
        ["result"]  = config.IncludeToolResults ? result : null,
    });

    internal static void Note(Run? run, string label, Dictionary<string, object?> facts)
    {
        if (run is null || Off)
            return;

        Dictionary<string, object?> payload = new(facts) { ["label"] = label };
        Write(run, "note", payload);
    }

    internal static void StandaloneNote(string agent, string threadKey, string label, Dictionary<string, object?> facts)
    {
        if (Off)
            return;

        try
        {
            if (runsByThread.TryGetValue(threadKey, out Run? existing))
            {
                Note(existing, label, facts);
                return;
            }

            string root = threadKey.StartsWith("dream-", StringComparison.OrdinalIgnoreCase) ? Paths.DreamLogs : Paths.DTILogs;
            Run scratch = new()
            {
                Id         = Guid.NewGuid().ToString("N")[..8],
                ExchangeId = ambientExchange.Value ?? "solo-" + Guid.NewGuid().ToString("N")[..8],
                RootThread = threadKey,
                Agent      = agent,
                ThreadKey  = threadKey,
                File       = Path.Combine(DayDir(root), $"{Sanitize($"{agent}_{threadKey}")}.jsonl"),
            };
            Note(scratch, label, facts);
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[SessionRecorder] failed to record note for {Agent}: {Error}", agent, ex.Message);
        }
    }

    private static void Remember(Run run)
    {
        runsByThread[run.ThreadKey] = run;
        runCacheOrder.Enqueue(run.ThreadKey);

        while (runCacheOrder.Count > RUN_CACHE_LIMIT && runCacheOrder.TryDequeue(out string? stale))
            if (!runCacheOrder.Contains(stale))
                runsByThread.TryRemove(stale, out _);
    }
    /// ##########################


    /// ##########################
    ///     Writing
    /// ##########################
    private static void Write(Run? run, string eventName, Dictionary<string, object?> payload)
    {
        if (run is null || Off)
            return;

        try
        {
            Dictionary<string, object?> line = new()
            {
                ["ts"]       = Stamp(),
                ["seq"]      = run.NextSeq(),
                ["run"]      = run.Id,
                ["exchange"] = run.ExchangeId,
                ["root"]     = run.RootThread,
                ["thread"]   = run.ThreadKey,
                ["agent"]    = run.Agent,
                ["event"]    = eventName,
            };
            foreach ((string key, object? value) in payload)
                line[key] = value;

            Append(run.File, line);
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[SessionRecorder] failed to write {Event} for {Agent}: {Error}", eventName, run.Agent, ex.Message);
        }
    }

    private static void AppendIndex(Dictionary<string, object?> line)
    {
        try { Append(Path.Combine(DayDir(Paths.DTILogs), "index.jsonl"), line); }
        catch (Exception ex) { Shared.Logger.LogWarning("[SessionRecorder] failed to write index: {Error}", ex.Message); }
    }

    // These fire a few times per second, so a buffered writer would lose events on a crash.
    private static void Append(string file, Dictionary<string, object?> line)
    {
        string json = JsonSerializer.Serialize(line, serializerOptions);
        lock (fileGates.GetOrAdd(file, _ => new object()))
            File.AppendAllText(file, json + "\n");
    }

    private static readonly JsonSerializerOptions serializerOptions = new()
    {
        WriteIndented = false,
        Encoder       = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    /// ##########################


    /// ##########################
    ///     Helpers
    /// ##########################
    private static string DayDir(string logRoot)
    {
        string dir = Path.Combine(logRoot, DateTime.Now.ToString("yyyy-MM-dd"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Stamp() => DateTime.Now.ToString("O");

    private static string RootOf(Thread thread)
    {
        Thread root = thread;
        while (root.Parent is { } parent)
            root = parent;
        return root.Key;
    }

    private static string[] ToolNames(object[] schemas)
    {
        List<string> names = new(schemas.Length);
        foreach (object schema in schemas)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(schema));
                names.Add(doc.RootElement.TryGetProperty("function", out JsonElement fn)
                          && fn.TryGetProperty("name", out JsonElement nm)
                    ? nm.GetString() ?? "?"
                    : "?");
            }
            catch { names.Add("?"); }
        }
        return names.ToArray();
    }

    private static int? FirstDifference(string[]? previous, string[] current)
    {
        if (previous is null)
            return null;
        int shared = Math.Min(previous.Length, current.Length);
        for (int i = 0; i < shared; i++)
            if (previous[i] != current[i])
                return i;
        return current.Length > previous.Length ? previous.Length : -1;
    }

    // Only compared against itself, so a non-cryptographic hash is enough.
    private static string Digest(string text)
    {
        const ulong OFFSET = 14695981039346656037;
        const ulong PRIME  = 1099511628211;

        ulong hash = OFFSET;
        foreach (byte b in Encoding.UTF8.GetBytes(text))
        {
            hash ^= b;
            hash *= PRIME;
        }
        return hash.ToString("x16");
    }
    /// ##########################


    /// ##########################
    ///     Disk session listing
    /// ##########################
    private static readonly string[] dTIRoots = [Paths.DTILogs, Paths.DreamLogs];

    public static List<DiskSession> ListTodaysSessions()
    {
        if (Off)
            return [];
        try
        {
            List<DiskSession> sessions = new();
            foreach (string root in dTIRoots)
            {
                string dir = Path.Combine(root, DateTime.Now.ToString("yyyy-MM-dd"));
                if (!Directory.Exists(dir))
                    continue;
                sessions.AddRange(Directory.GetFiles(dir, "*.jsonl")
                    .Where(f => !Path.GetFileName(f).Equals("index.jsonl", StringComparison.OrdinalIgnoreCase))
                    .Select(f =>
                    {
                        string name = Path.GetFileNameWithoutExtension(f);
                        long   size = new FileInfo(f).Length;
                        return new DiskSession(name, f, size);
                    }));
            }
            return sessions.OrderByDescending(s => new FileInfo(s.Path).LastWriteTime).ToList();
        }
        catch { return []; }
    }

    public static List<Dictionary<string, object?>>? ReadSessionFile(string stem)
    {
        if (Off)
            return null;
        try
        {
            string? path = dTIRoots
                .Select(root => Path.Combine(root, DateTime.Now.ToString("yyyy-MM-dd"), $"{Sanitize(stem)}.jsonl"))
                .FirstOrDefault(File.Exists);
            if (path is null)
                return null;
            List<Dictionary<string, object?>> lines = new List<Dictionary<string, object?>>();
            foreach (string line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    Dictionary<string, object?>? d = JsonSerializer.Deserialize<Dictionary<string, object?>>(line, serializerOptions);
                    if (d is not null)
                        lines.Add(d);
                }
                catch { /* malformed line — skip */ }
            }
            return lines;
        }
        catch { return null; }
    }

    public sealed record DiskSession(string Stem, string Path, long Bytes);

    private static double Round(double value) => Math.Round(value, 3);

    private static string Sanitize(string name)
    {
        StringBuilder sb = new(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 || c is ':' or ' ' ? '_' : c);
        string s = sb.ToString();
        return s.Length <= 120 ? s : s[..120];
    }
    /// ##########################
}
