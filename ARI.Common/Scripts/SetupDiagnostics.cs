namespace ARI.Common;

public class SetupException : Exception
{
    public string? Hint { get; }

    public SetupException(string message, string? hint = null) : base(message) => Hint = hint;
}

// Turns a failed install's output into one line saying what is missing and how to fix it.
public static class SetupDiagnostics
{
    public const string MSVC_BUILD_TOOLS_HINT =
        "Missing: Microsoft C++ Build Tools (needed to compile a package such as monotonic_align). " +
        "Install \"Desktop development with C++\" from https://visualstudio.microsoft.com/visual-cpp-build-tools/, then reinstall.";

    public static string? Diagnose(string output)
    {
        if (string.IsNullOrEmpty(output))
            return null;

        bool Has(string text) => output.Contains(text, StringComparison.OrdinalIgnoreCase);

        if (Has("Microsoft Visual C++") || Has("C++ Build Tools") || Has("vcvarsall"))
            return MSVC_BUILD_TOOLS_HINT;

        if (Has("WinError 206") || Has("filename or extension is too long"))
            return "Missing setting: Windows long-path support. Enable it (registry " +
                   "HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem\\LongPathsEnabled = 1, or Group Policy " +
                   "\"Enable Win32 long paths\"), then reinstall.";

        if (Has("No matching distribution found for torch") || Has("satisfies the requirement torch"))
            return "No compatible PyTorch wheel for this Python version. Install Python 3.11 or 3.12 (python.org) and reinstall.";

        if (Has("espeak"))
            return "Missing: espeak-ng. Restart ARI to trigger auto-install, or install manually: " +
                   "https://github.com/espeak-ng/espeak-ng/releases";

        return null;
    }
}
