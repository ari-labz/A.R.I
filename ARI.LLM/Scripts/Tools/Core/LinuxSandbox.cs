using System.Runtime.InteropServices;
using System.Text.Json;

namespace ARI.LLM;

// The Linux side of ShellSandbox, built on Landlock, the kernel's own sandbox: nothing to install, no root, and it works inside
// an ordinary container. A process can only fence itself in, so ARI.Core starts a second copy of itself with FLAG, which
// does that and then becomes the command. See Documentation/Server/Shell-Sandbox.md.
public static class LinuxSandbox
{
    private const string FLAG = "--ari-sandbox";
    // Older kernels (before 6.2) leave a way to empty files outside the allowed folders.
    private const int MIN_ABI = 3;
    private const int EXIT_NOT_FENCED = 126;

    /// <summary>Folders the command may write in, and files or folders it may not read. A hidden path also hides everything
    /// beside it that starts with the same name, such as a database's journal.</summary>
    internal sealed record Rules(string[] Write, string[] Hide);


    /// ##########################
    ///     In the server
    /// ##########################
    private static readonly Lazy<bool> available = new(() =>
        OperatingSystem.IsLinux() && Self is not null && syscall(SYS_CREATE_RULESET, IntPtr.Zero, 0, CREATE_RULESET_VERSION) >= MIN_ABI);

    internal static bool Available => available.Value;

    // Null when it runs through the dotnet command, which wouldn't know the flag.
    private static string? Self => Path.GetFileName(Environment.ProcessPath) == "ARI.Core" ? Environment.ProcessPath : null;

    internal static void Wrap(System.Diagnostics.ProcessStartInfo psi, Rules rules)
    {
        List<string> command = [FLAG, JsonSerializer.Serialize(rules), psi.FileName, .. psi.ArgumentList];
        psi.FileName = Self!;
        psi.ArgumentList.Clear();
        foreach (string part in command)
            psi.ArgumentList.Add(part);
    }


    /// ##########################
    ///     In the second copy
    /// ##########################
    public static bool IsRequest(string[] args) => args.Length >= 3 && args[0] == FLAG;

    /// <summary>Fences this process in and turns it into the command. Only returns if that failed, and then nothing has run.</summary>
    public static int Exec(string[] args)
    {
        try
        {
            FenceIn(JsonSerializer.Deserialize<Rules>(args[1])!);
            // .NET ignores this signal, and the command would inherit that: "yes | head" would never end.
            signal(SIGPIPE, IntPtr.Zero);
            string?[] command = [.. args[2..], null];
            execvp(args[2], command);
            Console.Error.WriteLine($"{args[2]}: {Marshal.GetLastPInvokeErrorMessage()}");
            return 127;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"The sandbox couldn't be set up, so the command was not run: {e.Message}");
            return EXIT_NOT_FENCED;
        }
    }

    private static void FenceIn(Rules rules)
    {
        ulong handled = ALL;
        long ruleset = Check(syscall(SYS_CREATE_RULESET, ref handled, sizeof(ulong), 0), "create the rules");
        string[] hidden = rules.Hide.Select(RealPath).ToArray();
        Allow((int)ruleset, "/", READ, hidden);
        foreach (string folder in rules.Write.Select(RealPath).Distinct())
            Allow((int)ruleset, folder, READ | WRITE, hidden);
        Check(prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0), "give up privileges");
        Check(syscall(SYS_RESTRICT_SELF, (int)ruleset, 0), "apply the rules");
    }

    // Landlock can only allow, never take back. So a folder with something hidden in it is not allowed as a whole: each thing in
    // it is allowed on its own, except the hidden ones, and of the folder itself only the list of names can be read.
    private static void Allow(int ruleset, string path, ulong rights, string[] hidden)
    {
        if (hidden.Any(h => path == h || path.StartsWith(h, StringComparison.Ordinal) && Path.GetDirectoryName(path) == Path.GetDirectoryName(h) || path.StartsWith(h + "/", StringComparison.Ordinal)))
            return;
        FileSystemInfo item = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        // What a link points at is allowed, or not, where it really is.
        if (!item.Exists || item.LinkTarget is not null)
            return;
        bool folder = item is DirectoryInfo;
        string inside = path == "/" ? "/" : path + "/";
        if (!folder || !hidden.Any(h => h.StartsWith(inside, StringComparison.Ordinal)))
        {
            AddRule(ruleset, path, folder ? rights : rights & FILE_RIGHTS);
            return;
        }
        AddRule(ruleset, path, READ_DIR);
        IEnumerable<string> children;
        try { children = Directory.GetFileSystemEntries(path); }
        catch (UnauthorizedAccessException) { return; }
        foreach (string child in children)
            Allow(ruleset, child, rights, hidden);
    }

    private static void AddRule(int ruleset, string path, ulong rights)
    {
        int fd = open(path, O_PATH | O_CLOEXEC);
        // Gone, or not ours to open: it stays out of reach.
        if (fd < 0)
            return;
        PathRule rule = new() { Allowed = rights, Parent = fd };
        long result = syscall(SYS_ADD_RULE, ruleset, RULE_PATH_BENEATH, ref rule, 0);
        string error = Marshal.GetLastPInvokeErrorMessage();
        close(fd);
        if (result < 0)
            throw new InvalidOperationException($"allow {path}: {error}");
    }

    private static string RealPath(string path)
    {
        string full = Path.GetFullPath(path).TrimEnd('/');
        if (full.Length == 0)
            return "/";
        // Any folder along the way can be a link, not just the last one.
        string real = "";
        foreach (string part in full.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string next = $"{real}/{part}";
            FileSystemInfo item = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            string? target = item.LinkTarget is null ? null : item.ResolveLinkTarget(true)?.FullName;
            real = target is null ? next : RealPath(target);
        }
        return real;
    }

    private static long Check(long result, string step)
        => result >= 0 ? result : throw new InvalidOperationException($"{step}: {Marshal.GetLastPInvokeErrorMessage()}");


    /// ##########################
    ///     Kernel interface
    /// ##########################
    private const long SYS_CREATE_RULESET = 444, SYS_ADD_RULE = 445, SYS_RESTRICT_SELF = 446;
    private const uint CREATE_RULESET_VERSION = 1;
    private const int RULE_PATH_BENEATH = 1, PR_SET_NO_NEW_PRIVS = 38, SIGPIPE = 13;
    private const int O_PATH = 0x200000, O_CLOEXEC = 0x80000;

    private const ulong EXECUTE = 1 << 0, WRITE_FILE = 1 << 1, READ_FILE = 1 << 2, READ_DIR = 1 << 3, TRUNCATE = 1 << 14;
    // Every right up to TRUNCATE: writing, creating, deleting and moving.
    private const ulong ALL = (1 << 15) - 1;
    private const ulong READ = EXECUTE | READ_FILE | READ_DIR;
    private const ulong WRITE = ALL & ~READ;
    // The rest only mean something on a folder, and the kernel refuses them on a file.
    private const ulong FILE_RIGHTS = EXECUTE | WRITE_FILE | READ_FILE | TRUNCATE;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PathRule
    {
        public ulong Allowed;
        public int Parent;
    }

    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, IntPtr attributes, nuint size, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, ref ulong attributes, nuint size, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, int ruleset, int type, ref PathRule rule, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, int ruleset, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int prctl(int option, ulong a, ulong b, ulong c, ulong d);
    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc")] private static extern IntPtr signal(int number, IntPtr handler);
    [DllImport("libc", SetLastError = true)] private static extern int execvp(string file, string?[] args);
}
