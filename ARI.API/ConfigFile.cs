namespace ARI.API;

// Temp file then swap, one writer at a time, so a crash or two quick saves can never leave a half-written AriConfig.json.
public static class ConfigFile
{
    private static readonly object gate = new();

    public static void Write(string path, string contents)
    {
        lock (gate)
        {
            string temp = path + ".tmp";
            File.WriteAllText(temp, contents);
            File.Move(temp, path, overwrite: true);
        }
    }
}
