using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Vesper.Companion.Processes;

/// <summary>
/// The processes she starts (the Claude Code chat session, background jobs), in one Windows Job Object that kills
/// them all when it closes. She runs inside the game: if the game exits or crashes, Windows closes the job's handle
/// and nothing she started is left running. <see cref="Dispose"/> does the same on a clean stop.
/// </summary>
public sealed class ChildProcesses : IDisposable
{
    readonly SafeFileHandle? _job;
    readonly object _gate = new();
    bool _disposed;

    public ChildProcesses()
    {
        if (OperatingSystem.IsWindows()) _job = CreateKillOnCloseJob();
    }

    /// <summary>True when children are in a job object (Windows, and it could be made).</summary>
    public bool Contained => _job is { IsInvalid: false };

    /// <summary>Why a child could not join the job (it still runs; stopping it kills its tree by hand).</summary>
    public string? Warning { get; private set; }

    /// <summary>Starts the process and puts it in the job. Its children (claude.cmd runs node under cmd.exe) join
    /// the job as they start.</summary>
    public Process Start(ProcessStartInfo psi)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var p = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {psi.FileName}");
            if (OperatingSystem.IsWindows() && Contained && !AssignProcessToJobObject(_job!, p.Handle))
                Warning = $"a child process is outside the job object: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
            return p;
        }
    }

    /// <summary>Ends a process and everything it started (killing cmd.exe alone would orphan the node under it),
    /// then waits up to <paramref name="wait"/> for it.</summary>
    public static async Task KillTreeAsync(Process p, TimeSpan? wait = null)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // gone already (or part of the tree was)
        }
        try
        {
            using var cts = new CancellationTokenSource(wait ?? TimeSpan.FromSeconds(5));
            await p.WaitForExitAsync(cts.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
        {
            // it did not go: the job object still takes it when she stops
        }
    }

    /// <summary>Kills every process still in the job.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _job?.Dispose(); // KILL_ON_JOB_CLOSE
        }
    }

    // ------------------------------------------------------------------ Win32

    const int JobObjectExtendedLimitInformation = 9;
    const uint JobObjectLimitKillOnJobClose = 0x2000;

    [SupportedOSPlatform("windows")]
    static SafeFileHandle? CreateKillOnCloseJob()
    {
        var h = CreateJobObjectW(IntPtr.Zero, null);
        if (h.IsInvalid) return null;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JobObjectLimitKillOnJobClose },
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var mem = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, mem, false);
            if (!SetInformationJobObject(h, JobObjectExtendedLimitInformation, mem, (uint)size))
            {
                h.Dispose();
                return null;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
        return h;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}

/// <summary>Finding programs the way Python's <c>shutil.which</c> does (PATH, and PATHEXT on Windows).</summary>
public static class Exe
{
    public static string? Which(string name, string? path = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [];
        IEnumerable<string> Candidates(string baseName)
        {
            if (exts.Length == 0 || exts.Any(e => baseName.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                yield return baseName;
            else
                foreach (var e in exts) yield return baseName + e;
        }
        if (name.Contains('/') || name.Contains('\\'))
            return Candidates(name).FirstOrDefault(File.Exists);
        var dirs = (path ?? Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in dirs)
        {
            foreach (var c in Candidates(Path.Combine(dir.Trim('"'), name)))
                if (File.Exists(c)) return c;
        }
        return null;
    }
}
