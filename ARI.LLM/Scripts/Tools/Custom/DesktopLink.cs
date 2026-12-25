namespace ARI.LLM;

// The user's own computer, reached through the desktop app while it is connected to a chat. Set by the desktop socket and cleared when it closes.
public sealed class DesktopLink(Func<int, string, Task<string>> request, Func<string, string, Task<string>> writeFile, Func<string, Task<byte[]>> readFile, Func<string, Task<string>> run)
{
    internal const string NOT_CONNECTED =
        "[Error: this chat works on the user's computer, and the desktop app isn't connected right now, so this can't run there. Ask them to open the desktop app.]";

    internal Task<string> Request(int port, string path) => request(port, path);
    internal Task<string> Write(string path, string content) => writeFile(path, content);
    /// <summary>Throws an IOException, with a reason she can read, when the file can't be read.</summary>
    internal Task<byte[]> ReadBytes(string path) => readFile(path);
    internal async Task<string> Read(string path)
    {
        try { return System.Text.Encoding.UTF8.GetString(await readFile(path)); }
        catch (IOException e) { return e.Message; }
    }

    private static readonly System.Text.RegularExpressions.Regex plainPath = new(@"^[\w./ -]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    // What changed in one file, or the whole file as added lines when there is no git history to compare it with.
    internal async Task<string> Change(string file)
    {
        if (plainPath.IsMatch(file))
        {
            string diff = await run($"git diff --no-color -U2 HEAD -- \"{file}\"");
            if (diff.IndexOf("diff --git", StringComparison.Ordinal) is >= 0 and int start)
                return diff[start..].TrimEnd('`', '\n') + "\n";
        }
        string text = await Read(file);
        return !text.StartsWith("[Error", StringComparison.Ordinal) ? $"+++ new file {file}\n" + string.Join("\n", text.Split('\n').Select(l => "+" + l.TrimEnd('\r'))) + "\n"
            : text.Contains("not found", StringComparison.OrdinalIgnoreCase) ? $"--- {file} (deleted or moved)\n"
            : $"--- {file} (couldn't be read from the user's computer: this says nothing about whether it exists)\n";
    }
}
