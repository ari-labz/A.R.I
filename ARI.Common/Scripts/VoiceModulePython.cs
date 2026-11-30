namespace ARI.Common;

// A module states its Python in a .python-version file; the interpreter is downloaded, never taken from the machine.
public static class VoiceModulePython
{
    public const string FALLBACK_VERSION = "3.11";

    public static string VersionFor(string moduleDir) => PythonRuntime.DeclaredVersion(moduleDir, FALLBACK_VERSION);

    public static Task<string> For(string moduleDir, CancellationToken ct = default) => PythonRuntime.Ensure(VersionFor(moduleDir), ct);
}
