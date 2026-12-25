using System.Collections.Concurrent;
using System.Text.Json;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

// Only deviations from the defaults are stored.
public sealed record ToolSetting(bool Enabled = true, bool Async = false, string? Group = null, bool? Pinned = null);

// Null fields are left alone; @default restores the shipped group.
public sealed record ToolPatch(bool? Enabled, bool? Async, string? Group, bool? Pinned = null);

public sealed record ToolInfo(string Name, string Description, string Group, string DEFAULT_GROUP, string Source,
                              string? Module, bool Enabled, bool Async, bool Pinned);

public sealed record ToolParam(string Name, string Type, bool Required, string Description);

public sealed record ToolDetail(string Name, string Description, string Source, string? Module, string Group, bool Enabled, bool Async, bool Pinned,
                                List<ToolParam> Parameters, string? Code, string? CodeFile, bool Editable);

public sealed record ToolGroupInfo(string Name, string Description, bool Custom, bool Enabled);

public static class ToolRegistry
{
    public const string DEFAULT_GROUP = "@default";

    private static readonly object Lock = new();
    private static Dictionary<string, ToolSetting>? settings;
    private static readonly ConcurrentDictionary<string, string> descriptions = new(StringComparer.OrdinalIgnoreCase);

    private static string FilePath => Path.Combine(Paths.PersistentData, "tool_settings.json");

    // So it is clear why they are missing when the module is off.
    internal static readonly string[] SystemTools = ["list_tools", "request_tools", "tool_search", "remember", "switch_pipeline"];

    private static readonly Dictionary<string, string> moduleOf = new(StringComparer.OrdinalIgnoreCase)
    {
        ["search_brain"] = "Brain", ["recall_memory"] = "Brain", ["ask_memory"] = "Brain", ["memories_on"] = "Brain", ["create_memory"] = "Brain",
        ["edit_memory"] = "Brain", ["delete_memory"] = "Brain", ["neighbours"] = "Brain",
        ["create_event"] = "Calendar", ["create_reminder"] = "Calendar", ["list_events"] = "Calendar", ["delete_entry"] = "Calendar", ["sleep"] = "Calendar",
        ["generate_image"] = "ImageGen", ["present_image"] = "ImageGen",
    };

    private static Dictionary<string, ToolSetting> Load()
    {
        lock (Lock)
        {
            if (settings is not null)
                return settings;
            try
            {
                settings = File.Exists(FilePath)
                    ? new(JsonSerializer.Deserialize<Dictionary<string, ToolSetting>>(File.ReadAllText(FilePath)) ?? new(), StringComparer.OrdinalIgnoreCase)
                    : new(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception e)
            {
                Shared.Logger.LogWarning(e, "[Tools] Could not read {Path}; using defaults.", FilePath);
                settings = new(StringComparer.OrdinalIgnoreCase);
            }
            return settings;
        }
    }

    private static void Save()
    {
        lock (Lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
        }
    }

    internal static bool IsEnabled(string name)
    {
        lock (Lock)
            return !Load().TryGetValue(name, out ToolSetting? s) || s.Enabled;
    }

    // So Ari doesn't have to find them first.
    private static readonly HashSet<string> defaultPinned = new(StringComparer.OrdinalIgnoreCase)
    {
        "read_file", "write_file", "edit_file", "list_directory", "search_files", "find_files", "deliver_file", "jobs",
        "fetch_page", "shell", "run_code", "todo", "show_visual", "search_brain", "recall_memory", "ask_memory", "ring_someone", "hang_up", "think", "settings", "present_image",
        // Beside "ring_someone", or she rings at once when asked for a call later. All four, or she thinks she can't list or cancel what she sets.
        // get_time as well, since they tell her to check it.
        "create_event", "create_reminder", "list_events", "delete_entry", "sleep", "get_time",
        // The file tools above need a workspace first, and her prompt tells her to make or attach one. When these
        // weren't loaded, the model server bent "create_scratchpad" into the nearest loaded name, create_reminder.
        "create_scratchpad", "list_projects", "create_project", "bind_project",
        // Only there in a conversation that has a project.
        "project_notes",
    };

    internal static bool IsPinned(string name)
    {
        lock (Lock) return Load().TryGetValue(name, out ToolSetting? s) && s.Pinned is { } p ? p
            : defaultPinned.Contains(name) || WebRoles.IsSearch(name) || PluginTools.Find(name) is { Tool.Pinned: true };
    }

    // A fixed order keeps the starting prompt the same, so it stays cached.
    internal static List<string> PinnedNames()
        => ToolFactories.AllNames().Where(IsPinned).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    internal static bool IsAsync(string name)
    {
        lock (Lock)
            return Load().TryGetValue(name, out ToolSetting? s) && s.Async;
    }

    // Null when untouched; empty when taken out of every group.
    internal static string? GroupOverride(string name)
    {
        lock (Lock)
            return Load().TryGetValue(name, out ToolSetting? s) ? s.Group : null;
    }

    // Only the first time, so the user's own changes stick.
    internal static void SeedIfNew(string name, string? group, bool async)
    {
        lock (Lock)
        {
            Dictionary<string, ToolSetting> all = Load();
            if (all.ContainsKey(name) || (group is null && !async))
                return;
            all[name] = new ToolSetting(Async: async, Group: group);
            Save();
        }
    }

    internal static string GroupOf(string name) => GroupOverride(name) ?? ToolGroups.BaseGroupOf(name) ?? "";
    internal static string DescriptionFor(string name) => Describe(name);

    internal static void ForgetDescription(string name) => descriptions.TryRemove(name, out _);

    public static bool Update(string name, ToolPatch patch)
    {
        if (!ToolFactories.AllNames().Contains(name, StringComparer.OrdinalIgnoreCase))
            return false;
        lock (Lock)
        {
            Dictionary<string, ToolSetting> all = Load();
            ToolSetting current = all.TryGetValue(name, out ToolSetting? s) ? s : new ToolSetting();
            string? group = patch.Group switch { null => current.Group, DEFAULT_GROUP => null, { } g => g.Trim() };
            ToolSetting next = current with { Enabled = patch.Enabled ?? current.Enabled, Async = patch.Async ?? current.Async, Group = group, Pinned = patch.Pinned ?? current.Pinned };
            if (next == new ToolSetting())
                all.Remove(name);
            else
                all[name] = next;
            Save();
        }
        ToolGroups.Rebuild();
        return true;
    }

    // Saves once.
    public static int UpdateMany(IEnumerable<string> names, ToolPatch patch)
    {
        HashSet<string> known = new(ToolFactories.AllNames(), StringComparer.OrdinalIgnoreCase);
        int n = 0;
        lock (Lock)
        {
            Dictionary<string, ToolSetting> all = Load();
            foreach (string name in names.Where(known.Contains).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ToolSetting current = all.TryGetValue(name, out ToolSetting? s) ? s : new ToolSetting();
                string? group = patch.Group switch { null => current.Group, DEFAULT_GROUP => null, { } g => g.Trim() };
                ToolSetting next = current with { Enabled = patch.Enabled ?? current.Enabled, Async = patch.Async ?? current.Async, Group = group, Pinned = patch.Pinned ?? current.Pinned };
                if (next == new ToolSetting())
                    all.Remove(name);
                else
                    all[name] = next;
                n++;
            }
            if (n > 0)
                Save();
        }
        if (n > 0)
            ToolGroups.Rebuild();
        return n;
    }

    public static ToolDetail? Detail(string name)
    {
        bool system = SystemTools.Contains(name);
        if (!system && !ToolFactories.AllNames().Contains(name, StringComparer.OrdinalIgnoreCase))
            return null;
        bool custom = CustomTools.IsCustom(name);
        List<ToolParam> ps = new();
        string description = Describe(name);
        try
        {
            if (ToolFactories.TryBuild(name, Scratch(), out Tool tool, ignoreSettings: true))
            {
                using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(tool.Schema));
                if (doc.RootElement.TryGetProperty("function", out JsonElement fn) && fn.TryGetProperty("parameters", out JsonElement pr)
                    && pr.TryGetProperty("properties", out JsonElement props))
                {
                    HashSet<string> required = pr.TryGetProperty("required", out JsonElement req)
                        ? req.EnumerateArray().Select(e => e.GetString() ?? "").ToHashSet() : new();
                    foreach (JsonProperty p in props.EnumerateObject())
                        ps.Add(new ToolParam(p.Name, p.Value.TryGetProperty("type", out JsonElement t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "string",
                                             required.Contains(p.Name), p.Value.TryGetProperty("description", out JsonElement d) ? d.GetString() ?? "" : ""));
                }
            }
        }
        catch { }

        string? code = null, codeFile = null;
        if (custom && CustomTools.FileOf(name) is { } file)
        {
            codeFile = file;
            code = CustomTools.ReadCode(file);
        }
        else if (ToolSources.For(name) is { } src)
        {
            codeFile = src.File;
            code = src.Code;
        }

        return new ToolDetail(name, description, system ? "system" : custom ? "custom" : "builtin", moduleOf.GetValueOrDefault(name),
            GroupOverride(name) ?? ToolGroups.BaseGroupOf(name) ?? "", system || IsEnabled(name), !system && IsAsync(name), system || IsPinned(name), ps, code, codeFile, custom);
    }

    private static readonly Lazy<string> emptyDir = new(() => Directory.CreateTempSubdirectory("ari-tools-").FullName);

    private static Thread Scratch() => new(ThreadPipeline.Dialogue, "tool-catalogue") { Internal = true, FilesystemRoot = emptyDir.Value };

    public static bool SetGroupEnabled(string group, bool enabled)
    {
        if (!ToolGroups.TryGet(group, out ToolGroupDef def))
            return false;
        lock (Lock)
        {
            Dictionary<string, ToolSetting> all = Load();
            foreach (string name in def.Tools)
            {
                ToolSetting next = (all.TryGetValue(name, out ToolSetting? s) ? s : new ToolSetting()) with { Enabled = enabled };
                if (next == new ToolSetting())
                    all.Remove(name);
                else
                    all[name] = next;
            }
            Save();
        }
        return true;
    }

    public static (List<ToolInfo> Tools, List<ToolGroupInfo> Groups) Catalogue()
    {
        List<ToolInfo> tools = new();
        foreach (string name in ToolFactories.AllNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            string? group = GroupOverride(name) ?? ToolGroups.BaseGroupOf(name);
            tools.Add(new ToolInfo(name, Describe(name), group ?? "", ToolGroups.BaseGroupOf(name) ?? "", CustomTools.IsCustom(name) ? "custom" : "builtin",
                                   moduleOf.GetValueOrDefault(name), IsEnabled(name), IsAsync(name), IsPinned(name)));
        }
        // Shown so everything Ari can use is visible.
        foreach (string name in SystemTools)
            tools.Add(new ToolInfo(name, Describe(name), "", "", "system", null, true, false, true));

        List<ToolGroupInfo> groups = ToolGroups.AllNames().OrderBy(g => g, StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            ToolGroups.TryGet(g, out ToolGroupDef def);
            return new ToolGroupInfo(g, def.Description, !ToolGroups.IsShipped(g), def.Tools.Any(IsEnabled));
        }).ToList();
        return (tools, groups);
    }

    // Many tools need context to build, so a blank thread stands in.
    private static string Describe(string name) => descriptions.GetOrAdd(name, n =>
    {
        try
        {
            if (PluginTools.Find(n) is { } provided)
                return provided.Tool.Description;
            string built = ToolFactories.TryBuild(n, Scratch(), out Tool tool, ignoreSettings: true) ? tool.SchemaDescription : "";
            return built.Length > 0 ? built : ToolSources.DescriptionOf(n);
        }
        catch { return ""; }
    });
}

// The model gets an immediate started message and the result later.
internal static class AsyncToolJobs
{
    internal enum JobState { Running, Finished, Failed, Cancelled }

    internal sealed class Job
    {
        internal required string Label;
        internal required string ToolName;
        internal required string Thread;
        internal required DateTime Started;
        internal required CancellationTokenSource Cancel;
        internal JobState State = JobState.Running;
        internal string? Result;
        internal DateTime? Finished;

        internal string StateText => State.ToString().ToLowerInvariant();
        internal string Summary => $"{Label}: {StateText}" + (Finished is { } f ? $" after {(f - Started).TotalSeconds:0.#}s" : $" for {(DateTime.Now - Started).TotalSeconds:0}s");
    }

    private const int MAX_KEPT_JOBS = 30;

    private static readonly TimeSpan maxRunTime = TimeSpan.FromMinutes(30);
    private static readonly ConcurrentDictionary<string, int> nextId = new();
    private static readonly ConcurrentDictionary<string, List<Job>> jobs = new();

    // So the tool stops when the job is stopped.
    internal static readonly AsyncLocal<CancellationToken> CurrentJob = new();

    // Finished jobs stay so they can be listed.
    internal static List<Job> For(string threadKey) { lock (jobs) return jobs.TryGetValue(threadKey, out List<Job>? l) ? l.ToList() : new(); }

    internal static Job? Find(string threadKey, string id) =>
        For(threadKey).FirstOrDefault(j => j.Label.Equals(id, StringComparison.OrdinalIgnoreCase) || j.Label.EndsWith("#" + id.TrimStart('#'), StringComparison.OrdinalIgnoreCase) && (id.All(char.IsDigit) || id.StartsWith('#')));

    internal static string Cancel(Job job)
    {
        if (job.State != JobState.Running)
            return $"{job.Label} had already {job.StateText}.";
        job.State = JobState.Cancelled;
        job.Finished = DateTime.Now;
        job.Cancel.Cancel();
        return $"{job.Label} cancelled; its result will be ignored.";
    }

    internal static ToolResult Start(Thread thread, Tool tool, string argsJson)
    {
        string label = $"{tool.Name} #{nextId.AddOrUpdate(thread.Key, 1, (_, n) => n + 1)}";
        string key   = thread.Key;
        Job job = new() { Label = label, ToolName = tool.Name, Thread = key, Started = DateTime.Now, Cancel = new CancellationTokenSource() };
        lock (jobs)
        {
            if (!jobs.TryGetValue(key, out List<Job>? list))
                jobs[key] = list = new();
            list.Add(job);
            if (list.Count > MAX_KEPT_JOBS)
                list.RemoveAt(0);
        }

        TimeSpan limit = TimeSpan.FromSeconds(Math.Max(maxRunTime.TotalSeconds, tool.TimeoutSeconds + 60));
        _ = Task.Run(async () =>
        {
            CurrentJob.Value = job.Cancel.Token;
            string text;
            try
            {
                ToolResult result = await tool.Execute(argsJson).WaitAsync(limit, job.Cancel.Token);
                result = tool.PostRun(thread, argsJson, result);
                // A picture can't be attached to a report that arrives later.
                text = result.Kind == ToolResult.ContentKind.Text ? result.Text
                    : result.Kind == ToolResult.ContentKind.Image && result.VisionNote.Length > 0
                        ? result.VisionNote + "\n(The picture isn't attached to this report: open the saved file with read_file to look at it.)"
                    : "it produced something that isn't text, which can't be handed over after the fact";
                job.State = JobState.Finished;
            }
            // Already reported to her by the cancel itself.
            catch (OperationCanceledException)
            {
                job.Result = "cancelled";
                return;
            }
            catch (TimeoutException)
            {
                // Stops the tool too, so it doesn't keep working for nobody.
                job.Cancel.Cancel();
                text = $"it ran past its {limit.TotalMinutes:0}-minute limit and was given up on";
                job.State = JobState.Failed;
            }
            catch (Exception e)
            {
                Shared.Logger.LogWarning(e, "[Tools] ({Thread}) async {Job} failed", key, label);
                text = $"it failed: {e.Message}";
                job.State = JobState.Failed;
            }
            job.Result = text;
            job.Finished = DateTime.Now;
            ParentReports.Send(key, $"tool:{label}", $"[Result of {label}, which you started in the background]\n{text}");
        });

        return $"{label} started in the background. Carry on — its result will reach you when it finishes, so don't wait for it. (Check on it or stop it with the jobs tool.)";
    }
}
