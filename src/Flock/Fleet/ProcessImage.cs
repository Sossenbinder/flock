using System.Reflection;
using System.Runtime.InteropServices;

namespace Flock.Fleet;

/// <summary>
/// Starts this program again in place of itself, with the same process id, arguments and environment, so neither systemd nor a
/// shell that started the agent notices. A silo that was stopped leaves work behind in its process: after a machine had been cut
/// off, the old silo's grain directory went on retrying and kept two processors busy for as long as the agent ran.
/// </summary>
internal static class ProcessImage
{
    private const int SigPipe = 13;

    /// <summary>Returns only when it did not work, or when flock is not the program (a test host).</summary>
    public static void StartAgain()
    {
        // The program file may have been replaced since: then the path leads to the new one.
        if (!OperatingSystem.IsLinux() || Assembly.GetEntryAssembly() != typeof(ProcessImage).Assembly
            || Environment.ProcessPath is not { } program || !File.Exists(program))
            return;
        string?[] arguments;
        try { arguments = [.. File.ReadAllText("/proc/self/cmdline").TrimEnd('\0').Split('\0'), null]; }
        catch (IOException) { return; }
        // .NET ignores it, and a program keeps what its predecessor ignored: every test process would inherit that.
        Signal(SigPipe, 0);
        Execv(program, arguments);
        Signal(SigPipe, 1);
    }

    [DllImport("libc", EntryPoint = "execv")]
    private static extern int Execv(string path, string?[] arguments);

    [DllImport("libc", EntryPoint = "signal")]
    private static extern nint Signal(int number, nint handler);
}
