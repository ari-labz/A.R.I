using System.Text.Json;

namespace ARI.LLM;

internal abstract class FileSystem
{
    private Func<FileSnapshots?> snapshotSource = () => null;
    internal FileSnapshots? Snapshots { get => snapshotSource(); init => snapshotSource = () => value; }
    internal Func<FileSnapshots?> SnapshotSource { init => snapshotSource = value; }

    internal void MarkRead(string argsJson)
    {
        if (Snapshots is null)
            return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.TryGetProperty("path", out JsonElement p) && p.GetString() is { } path)
                Snapshots.MarkRead(path);
        }
        catch { }
    }

    internal bool WasRead(string path) => Snapshots?.WasRead(path) ?? false;

    internal virtual bool GuardsOverwrites => false;

    internal virtual string? WriteTarget(string path) => null;


    public virtual Task<string> Read(string argsJson)    => Unavailable("read_file");

    public virtual Task<byte[]> ReadBytes(string path)
        => Task.FromException<byte[]>(new NotSupportedException("ReadBytes is not available for this project."));
    public virtual Task<string> Preview(string argsJson) => Unavailable("preview_file");
    public virtual Task<string> Edit(string argsJson)    => Unavailable("edit_file");
    public virtual Task<string> Write(string argsJson)   => Unavailable("write_file");
    public virtual Task<string> Search(string argsJson)  => Unavailable("search_files");
    public virtual Task<string> Find(string argsJson)    => Unavailable("find_files");
    public virtual Task<string> List(string argsJson)    => Unavailable("list_directory");
    public virtual Task<string> Delete(string argsJson)  => Unavailable("delete_file");
    public virtual Task<string> Move(string argsJson)    => Unavailable("move_file");
    public virtual Task<string> Run(string argsJson)     => Unavailable("run_command");

    private static Task<string> Unavailable(string op)
        => Task.FromResult($"[Error: {op} is not available for this project.]");
}
