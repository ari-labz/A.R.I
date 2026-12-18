using System.Reflection;
using System.Text.Json;

namespace ARI.LLM;

public enum ToolAccess { Read, Write, ReadWrite }

public abstract partial class Tool
{
    private ToolAttribute? Meta => GetType().GetCustomAttribute<ToolAttribute>();

    internal virtual string Name => Meta?.Name ?? GetType().Name;
    internal virtual object Schema => Meta is { } m
        ? ToolParams.Schema(m.Name, m.Description, ToolParams.Describe(GetType()))
        : throw new NotSupportedException($"{GetType().Name} doesn't describe itself; mark it with [Tool] and [Param].");
    internal virtual ToolAccess Access => Meta?.Access ?? ToolAccess.ReadWrite;

    internal string SchemaDescription
    {
        get
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(Schema));
                if (doc.RootElement.TryGetProperty("function", out JsonElement fn) &&
                    fn.TryGetProperty("description", out JsonElement desc))
                    return desc.GetString() ?? string.Empty;
            }
            catch { }
            return string.Empty;
        }
    }

    // Each call gets a fresh instance.
    internal virtual Task<ToolResult> Execute(string argsJson) => RunGuarded(argsJson, TimeoutSeconds, Name);
    internal int TimeoutSeconds => Meta?.TimeoutSeconds ?? 120;

    // Null is no marker.
    internal virtual Func<string, string>? Display => null;
    // Null is none.
    internal virtual Func<string, string>? DisplayAfter => null;
    // Null is none.
    internal virtual Func<string, string?>? StreamingDisplay => null;

    // Returned to drop the call and end the turn with what is already written.
    internal const string NOT_NEEDED = "not needed";

    // Return a message to block the call, null to allow.
    internal virtual string? StreamingPreCheck(Thread thread, string partialArgs) => null;
    internal virtual string? PreCheck(Thread thread, string argsJson) => null;

    internal virtual ToolResult PostRun(Thread thread, string argsJson, ToolResult result) => result;

    internal virtual string TooLarge(string argsJson, ToolSize size) => DefaultTooLarge(Name, size);

    internal static string DefaultTooLarge(string name, ToolSize size) => name switch
    {
        _ when name.Contains("search") || name.Contains("grep") || name.Contains("find") =>
            $"This search matched {size.Describe()}, too much to show. Search again with a more specific pattern or a smaller folder.",
        _ when name.Contains("read") || name.Contains("fetch") =>
            $"This was {size.Describe()}, too much to show at once. Read it in parts (a line range or a section).",
        "run_command" => $"This command printed {size.Describe()}, too much to show. Run it again with its output filtered (head, tail, grep) or sent to a file.",
        _ => $"This {name} result was {size.Describe()}, too big to show in full. Ask for less: a narrower scope, a more specific query, or a range.",
    };

    // A tool switched off since the turn began is refused.
    private Task<ToolResult> Dispatch(Thread thread, string argsJson)
    {
        if (!ToolRegistry.IsEnabled(Name))
            return Task.FromResult<ToolResult>($"[Error: the {Name} tool has been switched off in the control panel.]");
        if (!ToolRegistry.IsAsync(Name) || thread.Internal)
            return Execute(argsJson);
        return Task.FromResult(AsyncToolJobs.Start(thread, this, argsJson));
    }

    // The chat this tool was registered for, for tools that need to ask its owner something.
    protected Thread? Owner { get; private set; }

    internal void Register(Thread thread)
    {
        Owner = thread;
        thread.toolAccess[Name] = Access;
        thread.toolTooLarge[Name] = TooLarge;
        thread.RegisterTool(Name, Schema, argsJson => Dispatch(thread, argsJson), Display, DisplayAfter, StreamingDisplay,
            partialArgs => StreamingPreCheck(thread, partialArgs),
            argsJson    => PreCheck(thread, argsJson),
            (argsJson, result) => PostRun(thread, argsJson, result));
    }
}
