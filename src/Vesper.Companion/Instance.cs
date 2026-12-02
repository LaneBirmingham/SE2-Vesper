using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Companion;

/// <summary>Another companion is running already (its pid is in the message).</summary>
public sealed class AlreadyRunningException(string message) : Exception(message);

/// <summary>
/// One companion at a time: <c>companion.pid</c> in the data dir holds the running one's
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
        double? started;
        try
        {
            var o = PyJson.Parse(File.ReadAllText(pidFile))!;
            pid = (int)Py.Float(o["pid"]);
            started = o is JsonObject j && j["started"] is { } s ? (double?)Py.Float(s) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or PyValueError or PyTypeError
                                      or NullReferenceException or InvalidOperationException or OverflowException)
        {
            return null;
        }
        return pid != Environment.ProcessId && Alive(pid, started) ? pid : null;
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

    /// <summary>Whether the process is running and is the one that wrote the file: a process created after
    /// <paramref name="started"/> (the file's time, Unix seconds) only reuses the pid of one that is gone. The game
    /// does not remove the file when it exits, and Windows soon hands the pid out again.</summary>
    internal static bool Alive(int pid, double? started = null)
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
            if (!GetExitCodeProcess(h, out var code) || code != 259) return false; // STILL_ACTIVE
            if (started is { } t && GetProcessTimes(h, out var created, out _, out _, out _))
            {
                var createdUnix = (DateTime.FromFileTimeUtc(created) - DateTime.UnixEpoch).TotalSeconds;
                if (createdUnix > t + 2) return false; // a newer process with the old pid
            }
            return true;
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

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
}
