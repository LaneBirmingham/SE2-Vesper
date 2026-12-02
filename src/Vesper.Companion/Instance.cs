using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Companion;

/// <summary>Another companion is running already (its pid is in the message).</summary>
public sealed class AlreadyRunningException(string message) : Exception(message);

/// <summary>
/// One companion at a time (Python: <c>instance.py</c>): <c>companion.pid</c> in the data dir holds the running one's
/// pid. The launcher reads the same file to show whether Vesper is up. In the game the pid is the game's.
/// </summary>
public sealed class CompanionInstance : IDisposable
{
    readonly string _file;
    bool _released;

    CompanionInstance(string file) => _file = file;

    /// <summary>The pid of a live companion other than this process, or null.</summary>
    public static int? Running(string pidFile)
    {
        int pid;
        try
        {
            pid = (int)Py.Float(PyJson.Parse(File.ReadAllText(pidFile))!["pid"]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or PyValueError or PyTypeError
                                      or NullReferenceException or InvalidOperationException or OverflowException)
        {
            return null;
        }
        return pid != Environment.ProcessId && Alive(pid) ? pid : null;
    }

    /// <summary>Claims the pid file for this process; throws <see cref="AlreadyRunningException"/> when another
    /// companion holds it. Dispose releases it (only if it is still ours).</summary>
    public static CompanionInstance Claim(string pidFile)
    {
        if (Running(pidFile) is { } other) throw new AlreadyRunningException($"Vesper is already running (pid {other})");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pidFile))!);
        File.WriteAllText(pidFile, PyJson.Dumps(new JsonObject { ["pid"] = Environment.ProcessId, ["started"] = Py.Now() }));
        return new CompanionInstance(pidFile);
    }

    public void Dispose()
    {
        if (_released) return;
        _released = true;
        try
        {
            if ((int)Py.Float(PyJson.Parse(File.ReadAllText(_file))!["pid"]) == Environment.ProcessId) File.Delete(_file);
        }
        catch (Exception)
        {
            // gone or someone else's now
        }
    }

    internal static bool Alive(int pid)
    {
        if (pid <= 0) return false;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                return !p.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }
        var h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return false;
        try
        {
            return GetExitCodeProcess(h, out var code) && code == 259; // STILL_ACTIVE
        }
        finally
        {
            CloseHandle(h);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeProcess(IntPtr h, out uint code);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
}
