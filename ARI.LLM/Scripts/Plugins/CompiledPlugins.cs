using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using ARI.Common;
using ARI.Sdk;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

public interface IPluginHost : IAri
{
    ILoggerFactory Loggers { get; }
    LLMModule? Llm { get; }
    CancellationToken Stopping { get; }
    string PluginsFolder { get; }
    // Its failures get logged.
    void Track(Task task);
}

public static class CompiledPlugins
{
    public const long MAX_COMPILED_BYTES = 250_000_000;
    private const int MAX_ICON_BYTES = 512_000;
    private static readonly string[] allowedExtensions = [".dll", ".json", ".so", ".dylib", ".dat"];

    private sealed class Loaded
    {
        internal required IPlugin Plugin;
        internal required AssemblyLoadContext Alc;
        internal required string Version;
    }

    private static readonly ConcurrentDictionary<string, Loaded> byId = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim gate = new(1, 1);

    public static IPluginHost? Host { get; set; }

    public static bool IsCompiledFolder(string dir) => ScriptPlugins.ReadManifest(dir)?.Kind is { } k && k.Equals("compiled", StringComparison.OrdinalIgnoreCase);
    public static bool IsInstalled(string id) => Directory.Exists(Path.Combine(ScriptPlugins.Folder, id)) && IsCompiledFolder(Path.Combine(ScriptPlugins.Folder, id));

    public static bool IsPng(byte[] b) => b.Length is >= 8 and <= MAX_ICON_BYTES && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47;

    public static async Task ReloadAsync()
    {
        if (!Directory.Exists(ScriptPlugins.Folder))
            return;
        foreach (string dir in Directory.GetDirectories(ScriptPlugins.Folder).Where(IsCompiledFolder))
        {
            string id = Path.GetFileName(dir);
            if (byId.ContainsKey(id))
                continue;
            if (Load(id) is { } problem)
                Shared.Logger.LogWarning("[CompiledPlugins] {Id} didn't load: {Problem}", id, problem);
        }
        foreach (Loaded l in byId.Values)
            if (l.Plugin.Enabled && l.Plugin.State != PluginState.Running)
                await l.Plugin.StartAsync();
    }

    public static async Task<string?> InstallAsync(ZipArchive zip, PluginManifest manifest)
    {
        string id = manifest.Id;
        string entry = manifest.Entry ?? "";
        if (!entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.Contains('/') || entry.Contains('\\'))
            return "manifest.json needs an \"entry\": the plugin's .dll inside plugin/, like \"ARI.Plugin.Discord.dll\".";
        if (zip.GetEntry("plugin/" + entry) is null)
            return $"The package doesn't contain plugin/{entry}.";

        string folder = Path.Combine(ScriptPlugins.Folder, id);
        string staging = folder + ".staging-" + Guid.NewGuid().ToString("N")[..8];
        string backup = folder + ".backup-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(staging);
        try
        {
            long total = 0;
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                if (e.FullName.EndsWith('/'))
                    continue;
                string name = e.FullName.Replace('\\', '/');
                bool ok = name == ScriptPlugins.MANIFEST_FILE || name == ScriptPlugins.ICON_FILE
                    || (name.StartsWith("plugin/", StringComparison.Ordinal) && allowedExtensions.Contains(Path.GetExtension(name).ToLowerInvariant()));
                if (!ok)
                    return $"A compiled plugin package holds manifest.json, icon.png and, under plugin/, only .dll, .json and native library files. This one has \"{name}\".";
                if (name.Split('/').Any(part => part is ".." or "." or ""))
                    return $"\"{name}\" isn't a valid path.";
                if ((total += e.Length) > MAX_COMPILED_BYTES)
                    return "That package unpacks to too much.";
                string dest = Path.GetFullPath(Path.Combine(staging, name));
                if (!dest.StartsWith(Path.GetFullPath(staging) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    return $"\"{name}\" isn't a valid path.";
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                e.ExtractToFile(dest);
            }
            if (File.Exists(Path.Combine(staging, ScriptPlugins.ICON_FILE)) && !IsPng(File.ReadAllBytes(Path.Combine(staging, ScriptPlugins.ICON_FILE))))
                return "icon.png has to be a PNG under 500 KB.";

            bool had = Directory.Exists(folder);
            bool wasOn = byId.TryGetValue(id, out Loaded? old) && old.Plugin.State == PluginState.Running;
            if (old is not null)
                await RemoveAsync(id);
            if (had)
            {
                string settings = Path.Combine(folder, "settings.json");
                if (File.Exists(settings))
                    File.Copy(settings, Path.Combine(staging, "settings.json"), overwrite: true);
                Directory.Move(folder, backup);
            }
            Directory.Move(staging, folder);

            string? problem = Load(id);
            if (problem is not null)
            {
                await RemoveAsync(id);
                Directory.Delete(folder, recursive: true);
                if (had)
                {
                    Directory.Move(backup, folder);
                    Load(id);
                }
                return $"The plugin didn't install: {problem}";
            }
            if (byId.TryGetValue(id, out Loaded? now) && (wasOn || now.Plugin.Enabled))
                await now.Plugin.StartAsync();
            return null;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
            try { if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true); } catch { }
        }
    }

    // So they let go of what they hold before ARI exits.
    public static async Task StopAllAsync(TimeSpan perPlugin)
    {
        foreach (Loaded l in byId.Values)
            try { await l.Plugin.StopAsync().WaitAsync(perPlugin); } catch { /* best-effort: shutdown carries on */ }
    }

    public static async Task RemoveAsync(string id)
    {
        await gate.WaitAsync();
        try
        {
            if (byId.TryRemove(id, out Loaded? l))
            {
                try { await l.Plugin.StopAsync(); } catch { }
                PluginRegistry.Unregister(id);
                try { l.Alc.Unload(); } catch { }
            }
        }
        finally { gate.Release(); }
    }

    private static string? Load(string id)
    {
        string folder = Path.Combine(ScriptPlugins.Folder, id);
        PluginManifest? manifest = ScriptPlugins.ReadManifest(folder);
        if (manifest?.Entry is not { Length: > 0 } entry)
            return "manifest.json has no entry.";
        string dll = Path.Combine(folder, "plugin", entry);
        if (!File.Exists(dll))
            return $"plugin/{entry} is missing.";
        if (Host is null)
            return "The host isn't ready.";

        PluginLoadContext alc = new(id, dll);
        try
        {
            Assembly asm = alc.LoadFromAssemblyPath(dll);
            List<Type> types = asm.GetTypes().Where(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t)).ToList();
            if (types.Count != 1)
            {
                alc.Unload();
                return types.Count == 0 ? "No class in the plugin implements IPlugin." : "More than one class implements IPlugin.";
            }
            Type type = types[0];
            object? instance = type.GetConstructor([typeof(IPluginHost)]) is { } withHost ? withHost.Invoke([Host])
                : type.GetConstructor(Type.EmptyTypes) is { } plain ? plain.Invoke([])
                : null;
            if (instance is not IPlugin plugin)
            {
                alc.Unload();
                return $"{type.Name} needs a constructor taking IPluginHost, or none.";
            }
            if (!plugin.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                alc.Unload();
                return $"The plugin says its id is \"{plugin.Id}\" but the package says \"{id}\".";
            }

            byId[id] = new Loaded { Plugin = plugin, Alc = alc, Version = manifest.Version ?? "" };
            PluginRegistry.Register(plugin);
            Shared.Logger.LogInformation("[CompiledPlugins] {Id} {Version} loaded.", id, manifest.Version);
            return null;
        }
        catch (Exception e)
        {
            try { alc.Unload(); } catch { }
            return (e.InnerException ?? e).Message;
        }
    }

    public static string? VersionOf(string id) => byId.TryGetValue(id, out Loaded? l) ? l.Version : ScriptPlugins.ReadManifest(Path.Combine(ScriptPlugins.Folder, id))?.Version;

    private sealed class PluginLoadContext(string id, string entryPath) : AssemblyLoadContext("plugin_" + id, isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(entryPath);
        private readonly string dir = Path.GetDirectoryName(entryPath)!;

        protected override Assembly? Load(AssemblyName name)
        {
            // A plugin needing a newer copy than ARI's brings its own.
            if (Default.Assemblies.Any(a => a.GetName().Name == name.Name && (name.Version is null || a.GetName().Version >= name.Version)))
                return null;
            string? path = resolver.ResolveAssemblyToPath(name);
            if (path is null && File.Exists(Path.Combine(dir, name.Name + ".dll")))
                path = Path.Combine(dir, name.Name + ".dll");
            return path is null ? null : LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string? path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
}
