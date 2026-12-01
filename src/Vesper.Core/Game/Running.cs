using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Vesper.Core.Game;

/// <summary>
/// What one running game process is doing, as far as its log tells (Python: <c>running.GameSession</c>).
/// </summary>
/// <param name="State">"starting" | "menu" | "world" | "leaving" | "exiting" | "unknown".</param>
/// <param name="Worlds">Folder and display names of the loaded world (lower case).</param>
public sealed record GameSession(int? Pid, string? Log, string State, IReadOnlySet<string> Worlds, string Detail = "")
{
    public bool HasLoaded(IEnumerable<string> names) => names.Any(n => Worlds.Contains(n.ToLowerInvariant()));

    public string Describe()
    {
        var what = State switch
        {
            "starting" => "is starting up",
            "menu" => "is at the main menu",
            "world" => "has a world loaded" + (Worlds.Count > 0 ? $" ({string.Join(", ", Worlds.Order(StringComparer.Ordinal))})" : ""),
            "leaving" => "is leaving a world (finishing its last save)",
            "exiting" => "is shutting down",
            _ => "is running, but its state is unknown",
        };
        return $"Space Engineers 2 (pid {(Pid?.ToString() ?? "None")}) {what}" + (Detail.Length > 0 ? $": {Detail}" : "");
    }
}

/// <summary>Is it safe to write a world (Python: <c>running.GameCheck</c>).</summary>
public sealed record GameCheck(bool Ok, string Message, IReadOnlyList<GameSession> Sessions);

/// <summary>
/// Is Space Engineers 2 running, and which world does it have loaded? (Python: <c>game/running.py</c>.)
///
/// World saves may only be edited while the game does not have that world loaded: a loaded world is saved again by
/// the game (autosave, quick save, save on exit) and that save would overwrite the edit. The game being open at the
/// main menu, or playing a different world, is fine.
///
/// The game writes one log per process, named after its process id:
/// <c>&lt;data dir&gt;/Temp/Logs/SpaceEngineers2_&lt;yymmdd&gt;_&lt;hhmmss&gt;_&lt;ms&gt;_&lt;pid&gt;.log</c>. Lines this
/// relies on (WorldSessionComponent / GameAppComponent, checked on build 4.0.0.3169):
/// <code>
/// GameAppComponent.TransitionToMainMenu() - START              leaving a world (also at startup); a save may still
///                                                               be running, the game waits for it next
/// TransitionToMenu listener activated: &lt;name&gt;                  saves are finished, the main menu is coming up
/// LoadGameAsync &lt;scenario&gt; save:&lt;container&gt; saveBackup:&lt;backup&gt; mods:     a world starts loading
/// Loading save &lt;container id&gt; - version: ...                    (&lt;container&gt;_0 when a backup is promoted)
/// [Saving] Starting autosave &lt;container&gt;                         autosaves name the save folder
/// [Saving] Finished save &lt;display name&gt;: Success                 manual saves name the world
/// LOADING_TIME|ApplicationExit / WriteLine Closed                shutting down
/// </code>
/// Anything the parser does not recognise counts as "unknown", which blocks edits: a missed state must never let an
/// edit through.
/// </summary>
public static class Running
{
    public const string ExeName = "SpaceEngineers2.exe";

    const string Leaving = "GameAppComponent.TransitionToMainMenu() - START";
    const string Menu = "TransitionToMenu listener activated:";
    static readonly Regex Load = new(@"LoadGameAsync .*?save:(.*?) saveBackup:(.*?) mods:", RegexOptions.CultureInvariant);
    static readonly Regex LoadingSave = new(@"Loading save (.+?) - version:", RegexOptions.CultureInvariant);
    static readonly Regex Autosave = new(@"\[Saving\] (?:Starting|Finished) autosave (.+?)(?:: \w+)?\s*$", RegexOptions.CultureInvariant);
    static readonly Regex SaveDone = new(@"\[Saving\] Finished save (.+?): \w+\s*$", RegexOptions.CultureInvariant);
    static readonly Regex Promoted = new(@"_\d+$", RegexOptions.CultureInvariant);
    static readonly Regex MainLog = new(@"^SpaceEngineers2_\d{6}_\d{6}_\d+_(\d+)\.log$", RegexOptions.CultureInvariant);
    static readonly string[] Exit = ["LOADING_TIME|ApplicationExit", "WriteLine Closed"];

    static readonly AsyncLocal<Func<IReadOnlyList<int>>?> FakePids = new();

    /// <summary>Tests: <see cref="GamePids"/> answers <paramref name="pids"/> on this async flow until disposed (the
    /// real machine's game may be running while tests run).</summary>
    public static IDisposable FakeGamePids(params int[] pids) => FakeGamePids(() => pids);

    public static IDisposable FakeGamePids(Func<IReadOnlyList<int>> pids)
    {
        var before = FakePids.Value;
        FakePids.Value = pids;
        return new Restore(() => FakePids.Value = before);
    }

    sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    public static string LogsDir() => Path.Combine(Paths.DataDir(), "Temp", "Logs");

    /// <summary>Process ids of running game clients (Windows; Proton/Wine processes on Linux).</summary>
    public static IReadOnlyList<int> GamePids() => FakePids.Value is { } fake ? fake() : ClientPids(GameProcesses());

    /// <summary>The game clients among (pid, parent pid) game processes. Started from Steam, SpaceEngineers2.exe is
    /// a launcher that starts the real client as a child process of the same name and stays alive without writing a
    /// log. A game process with a game child is that launcher.</summary>
    public static List<int> ClientPids(IReadOnlyList<(int Pid, int ParentPid)> procs)
    {
        var parents = procs.Select(p => p.ParentPid).ToHashSet();
        return procs.Where(p => !parents.Contains(p.Pid)).Select(p => p.Pid).ToList();
    }

    /// <summary>(pid, parent pid) of every running SpaceEngineers2.exe. Throws <see cref="InvalidOperationException"/>
    /// when the processes cannot be listed.</summary>
    public static List<(int Pid, int ParentPid)> GameProcesses()
    {
        if (OperatingSystem.IsWindows()) return WindowsProcesses(ExeName);
        var o = new List<(int, int)>();
        foreach (var d in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(d), out var pid)) continue;
            try
            {
                var cmd = File.ReadAllBytes(Path.Combine(d, "cmdline"));
                if (!Encoding.Latin1.GetString(cmd).Contains(ExeName, StringComparison.OrdinalIgnoreCase)) continue;
                var stat = File.ReadAllText(Path.Combine(d, "stat"));
                o.Add((pid, int.Parse(stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[1])));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
            {
            }
        }
        return o;
    }

    static List<(int, int)> WindowsProcesses(string exe)
    {
        var snap = CreateToolhelp32Snapshot(0x2, 0); // TH32CS_SNAPPROCESS
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            throw new InvalidOperationException("cannot list processes to check whether the game is running " +
                                                $"(error {Marshal.GetLastPInvokeError()})");
        var o = new List<(int, int)>();
        try
        {
            var e = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            var ok = Process32FirstW(snap, ref e);
            while (ok)
            {
                if (string.Equals(e.szExeFile, exe, StringComparison.OrdinalIgnoreCase))
                    o.Add(((int)e.th32ProcessID, (int)e.th32ParentProcessID));
                ok = Process32NextW(snap, ref e);
            }
        }
        finally
        {
            CloseHandle(snap);
        }
        return o;
    }

    /// <summary>Main game logs (not the _Mission/_Render12/_Stats side logs), newest first.</summary>
    static List<string> MainLogs(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles()
                .Where(f => MainLog.IsMatch(f.Name))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.FullName)
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static string? LogForPid(int pid, string? folder = null)
    {
        foreach (var p in MainLogs(folder ?? LogsDir()))
        {
            var stem = Path.GetFileNameWithoutExtension(p);
            if (stem[(stem.LastIndexOf('_') + 1)..] == pid.ToString()) return p;
        }
        return null;
    }

    /// <summary>(state, names of the loaded world) at the end of a game log.</summary>
    public static (string State, HashSet<string> Worlds) ParseLog(string text)
    {
        var state = "starting";
        var worlds = new HashSet<string>(StringComparer.Ordinal);
        var seenMarker = false;
        foreach (var line in SplitLines(text))
        {
            if (line.Contains(Menu, StringComparison.Ordinal))
            {
                (state, worlds, seenMarker) = ("menu", new HashSet<string>(StringComparer.Ordinal), true);
                continue;
            }
            if (line.Contains(Leaving, StringComparison.Ordinal))
            {
                if (state == "world") state = "leaving"; // keep the names: the world may still be saving
                seenMarker = true;
                continue;
            }
            var m = Load.Match(line);
            if (m.Success)
            {
                (state, seenMarker) = ("world", true);
                worlds = new HashSet<string>(StringComparer.Ordinal);
                var name = PyStrip(m.Groups[1].Value).ToLowerInvariant();
                if (name.Length > 0) worlds.Add(name);
                continue;
            }
            if (Exit.Any(x => line.Contains(x, StringComparison.Ordinal)))
            {
                (state, seenMarker) = ("exiting", true);
                continue;
            }
            if (state is not ("world" or "leaving")) continue;
            m = LoadingSave.Match(line);
            if (!m.Success) m = Autosave.Match(line);
            if (!m.Success) m = SaveDone.Match(line);
            if (m.Success)
            {
                var name = PyStrip(m.Groups[1].Value).ToLowerInvariant();
                worlds.Add(name);
                worlds.Add(Promoted.Replace(name, "")); // promoted backups load as "<container>_0"
            }
        }
        return (seenMarker ? state : "starting", worlds);
    }

    // str.splitlines(): every line break Python knows
    static bool LineBreak(char c) => c is '\n' or '\r' or '\v' or '\f' or (char)0x1c or (char)0x1d or (char)0x1e
        or (char)0x85 or (char)0x2028 or (char)0x2029;

    static IEnumerable<string> SplitLines(string text)
    {
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (!LineBreak(text[i])) continue;
            yield return text[start..i];
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            start = i + 1;
        }
        if (start < text.Length) yield return text[start..];
    }

    static string PyStrip(string s) => s.Trim();

    /// <summary>One entry per running game process.</summary>
    public static List<GameSession> Sessions()
    {
        var o = new List<GameSession>();
        var folder = LogsDir();
        foreach (var pid in GamePids())
        {
            var log = LogForPid(pid, folder);
            if (log is null)
            {
                // Proton reports Linux pids while the log carries the Windows pid: fall back to the newest open log
                var open = MainLogs(folder).Where(p => !LogClosed(p)).ToList();
                log = open.Count == 1 ? open[0] : null;
            }
            if (log is null)
            {
                o.Add(new GameSession(pid, null, "unknown", new HashSet<string>(), $"no log for this process in {folder}"));
                continue;
            }
            string text;
            try
            {
                text = ReadShared(log);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                o.Add(new GameSession(pid, log, "unknown", new HashSet<string>(), $"cannot read {log}: {e.Message}"));
                continue;
            }
            var (state, worlds) = ParseLog(text);
            o.Add(new GameSession(pid, log, state, worlds));
        }
        return o;
    }

    // The game holds its log open for writing: read it the way Python's open() does (shared).
    static string ReadShared(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(f, new UTF8Encoding(false, false), detectEncodingFromByteOrderMarks: false);
        return r.ReadToEnd();
    }

    static bool LogClosed(string p)
    {
        try
        {
            using var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            f.Seek(Math.Max(0, f.Length - 4096), SeekOrigin.Begin);
            using var r = new StreamReader(f, new UTF8Encoding(false, false));
            var tail = r.ReadToEnd();
            return Exit.Any(x => tail.Contains(x, StringComparison.Ordinal));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Is it safe to write the world known by <paramref name="names"/> (folder name, display name)?</summary>
    public static GameCheck CheckWorldNotLoaded(IReadOnlyCollection<string> names)
    {
        List<GameSession> running;
        try
        {
            running = Sessions();
        }
        catch (InvalidOperationException e)
        {
            return new GameCheck(false, e.Message, []);
        }
        if (running.Count == 0) return new GameCheck(true, "Space Engineers 2 is not running", running);
        foreach (var s in running)
        {
            if (s.State is "menu" or "exiting") continue;
            if (s.State is "world" or "leaving" && s.Worlds.Count > 0 && !s.HasLoaded(names)) continue; // another world
            if (s.State == "world")
            {
                var why = s.Worlds.Count > 0 ? "this world is loaded in the game" : "a world is loading and vesper cannot tell which";
                return new GameCheck(false, $"{s.Describe()}: {why}. Exit to the main menu (or quit) first, then retry; " +
                                            "the game would overwrite the edit when it saves", running);
            }
            return new GameCheck(false, $"{s.Describe()}. Wait for the main menu (or quit the game), then retry", running);
        }
        return new GameCheck(true, string.Join("; ", running.Select(s => s.Describe())), running);
    }

    /// <summary>One line about the game: every running process's state, or "not running".</summary>
    public static string DescribeGame()
    {
        List<GameSession> running;
        try
        {
            running = Sessions();
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
        return running.Count > 0 ? string.Join("; ", running.Select(s => s.Describe())) : "Space Engineers 2 is not running";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool Process32FirstW(IntPtr snap, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool Process32NextW(IntPtr snap, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
}
