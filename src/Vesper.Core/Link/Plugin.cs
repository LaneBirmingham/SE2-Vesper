using System.Diagnostics;
using System.Text;
using Vesper.Core.Game;
using Vesper.Core.Json;

namespace Vesper.Core.Link;

/// <summary>Building, installing or enabling the plugin failed (Python: <c>PluginError</c>).</summary>
public sealed class PluginException(string message) : Exception(message);

/// <summary>Where vesper.exe runs from: a source checkout, the release zip, or neither.</summary>
public static class Install
{
    static readonly AsyncLocal<string?> BaseOverride = new();

    /// <summary>The folder vesper.exe is in (tests: whatever <see cref="UseBase"/> set on this async flow).</summary>
    public static string BaseDir => BaseOverride.Value ?? AppContext.BaseDirectory;

    /// <summary>Tests: look for the checkout or the release zip from <paramref name="dir"/> until disposed.</summary>
    public static IDisposable UseBase(string? dir)
    {
        var before = BaseOverride.Value;
        BaseOverride.Value = dir;
        return new Undo(() => BaseOverride.Value = before);
    }

    sealed class Undo(Action a) : IDisposable
    {
        public void Dispose() => a();
    }

    static IEnumerable<string> Ancestors()
    {
        for (var d = new DirectoryInfo(BaseDir); d is not null; d = d.Parent) yield return d.FullName;
    }

    /// <summary>The source checkout vesper.exe was built in (the folder holding SE2Vesper/SE2Vesper.slnx), or null.</summary>
    public static string? RepoRoot() =>
        Ancestors().FirstOrDefault(d => File.Exists(Path.Combine(d, "SE2Vesper", "SE2Vesper.slnx")));

    /// <summary>The release zip's folder (the plugin DLLs and launch.cmd), if vesper.exe runs from one.</summary>
    public static string? PackagedDir() =>
        Ancestors().FirstOrDefault(d => File.Exists(Path.Combine(d, Plugin.EntryDll)) && File.Exists(Path.Combine(d, "launch.cmd")));
}

/// <summary>
/// Building, deploying and enabling the SE2 Vesper game plugin (Python: <c>link/plugin.py</c>; <c>SE2Vesper/</c>, laid
/// out like the PrototypeEngineers prototypes).
///
/// Files the game loads (<see cref="InstallDir"/>): SE2Vesper.Loader.dll (the entry, -plugins: or DEV_PLUGINS: loads
/// SE2Vesper.dll inside a try/catch), SE2Vesper.dll with 0Harmony.dll next to it, Vesper.Companion.dll (Vesper herself
/// runs inside the plugin) with Vesper.Voice.dll, NAudio and sherpa-onnx, VesperHolo/ (the Vesper Holo Table block, a
/// content project the plugin adds at startup). They are in the release zip's folder (launch.cmd starts the
/// game with them), or SE2Vesper/bin/Deploy in a source checkout; SE2_VESPER_PLUGIN overrides both.
///
/// Files the running plugin writes (<see cref="Paths.LinkDir"/>, %APPDATA%/SpaceEngineers2/Vesper): its logs,
/// status.json, features.json, and the switches read at game start: disabled (kill switch), autoload (testing),
/// no-holo-block, no-companion (Vesper herself stays off), and Vesper.url (her settings page, while she runs).
///
/// Loading: the game loads the plugins in the first -plugins: launch argument (launch.cmd, the SE2 Launcher, the
/// Prototype Hub) and in DEV_PLUGINS of Game2/SpaceEngineers2.runtimeconfig.json. <see cref="SetEnabled"/> appends
/// the plugin to DEV_PLUGINS (keeping what is there, with a backup), so it loads however the game is started. A game
/// update or "verify files" restores the original file, which simply leaves it off. A DEV_PLUGINS entry pointing at a
/// missing file makes the game show an error and exit, so <see cref="Uninstall"/> always disables first. Before 0.2
/// the plugin was installed as &lt;SE2 install&gt;/VesperLink/VesperLink.dll: enabling and disabling drop those
/// entries too, and uninstalling removes the old files.
/// </summary>
public static class Plugin
{
    public const string EntryDll = "SE2Vesper.Loader.dll";
    public const string PluginDll = "SE2Vesper.dll";
    // Vesper herself runs inside the plugin: her assemblies, NAudio (sound) and sherpa-onnx (speech, with its natives)
    // deploy next to it. Without them the link still loads and she stays off.
    public static readonly string[] CompanionFiles = ["Vesper.Companion.dll", "Vesper.Voice.dll", "NAudio.Core.dll",
        "NAudio.Wasapi.dll", "System.Numerics.Tensors.dll", "sherpa-onnx.dll", "sherpa-onnx-c-api.dll", "onnxruntime.dll"];
    public static readonly string[] PluginFiles = [EntryDll, PluginDll, "0Harmony.dll", .. CompanionFiles];
    public static readonly string[] PdbFiles = ["SE2Vesper.pdb", "SE2Vesper.Loader.pdb"];
    public const string HoloProject = "VesperHolo"; // SE2Vesper/content/VesperHolo: the Vesper Holo Table block
    public const string RuntimeConfig = "SpaceEngineers2.runtimeconfig.json";
    public const string BackupSuffix = ".vesper-backup";
    public const string LegacyDir = "VesperLink"; // <SE2 install>/VesperLink, before 0.2
    static readonly string[] LegacyFiles = ["VesperLink.dll", "VesperLink.Game.dll", "VesperLink.Core.dll", "0Harmony.dll",
        "VesperLink.pdb", "VesperLink.Game.pdb", "VesperLink.Core.pdb", "status.json", "disabled"];

    /// <summary><c>SE2Vesper/</c> of a source checkout, if vesper runs from one.</summary>
    public static string? SourceDir() => Install.RepoRoot() is { } r ? Path.Combine(r, "SE2Vesper") : null;

    /// <summary>Where the plugin files the game loads are.</summary>
    public static string InstallDir()
    {
        if (Environment.GetEnvironmentVariable("SE2_VESPER_PLUGIN") is { Length: > 0 } env) return PyPath.Str(env);
        if (Install.PackagedDir() is { } d) return d;
        if (SourceDir() is { } src) return Path.Combine(src, "bin", "Deploy");
        throw new PluginException("no plugin here: run vesper from the release zip's folder or a source checkout, " +
                                  "or set SE2_VESPER_PLUGIN to the folder holding SE2Vesper.Loader.dll");
    }

    public static string EntryPath() => Path.Combine(InstallDir(), EntryDll);

    public static string Game2Dir() => Path.Combine(PyPath.Str(Paths.InstallDir()), "Game2");

    public static string RuntimeConfigPath() => Path.Combine(Game2Dir(), RuntimeConfig);

    /// <summary>The pre-0.2 install folder, when it still holds the old plugin.</summary>
    public static string? LegacyFolder()
    {
        string d;
        try
        {
            d = Path.Combine(PyPath.Str(Paths.InstallDir()), LegacyDir);
        }
        catch (NotFoundException)
        {
            return null;
        }
        return File.Exists(Path.Combine(d, "VesperLink.dll")) ? d : null;
    }

    // ------------------------------------------------------------------ enable / disable

    static JsonDict ReadConfig(string path)
    {
        string text;
        try
        {
            text = PyText.Read(path, sig: true);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new PluginException($"{path} not found (is the game installed there?)");
        }
        try
        {
            return PyJson.Loads(text) as JsonDict ?? throw new PluginException($"{path} is not valid JSON (not an object); restore it with Steam 'verify files'");
        }
        catch (PyJsonDecodeException e)
        {
            throw new PluginException($"{path} is not valid JSON ({e.Message}); restore it with Steam 'verify files'");
        }
    }

    static List<string> Entries(object? value) =>
        (value as string ?? "").Split(';').Where(e => e.Trim().Length > 0).ToList();

    static bool Same(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    /// <summary>A DEV_PLUGINS entry of this plugin, wherever it was installed (this version's loader or the old shim).</summary>
    static bool Ours(string entry)
    {
        var name = PyPath.Name(entry.Trim()).ToLowerInvariant();
        return name == EntryDll.ToLowerInvariant() || name == PluginDll.ToLowerInvariant() || name == "vesperlink.dll";
    }

    static JsonDict Props(JsonDict cfg)
    {
        if (!(cfg.TryGetValue("runtimeOptions", out var ro) && ro is JsonDict r)) cfg["runtimeOptions"] = r = new JsonDict();
        if (!(r.TryGetValue("configProperties", out var cp) && cp is JsonDict p)) r["configProperties"] = p = new JsonDict();
        return p;
    }

    public static bool IsEnabled(string? config = null)
    {
        var cfg = ReadConfig(config ?? RuntimeConfigPath());
        var dev = cfg.TryGetValue("runtimeOptions", out var ro) && ro is JsonDict r && r.TryGetValue("configProperties", out var cp)
                  && cp is JsonDict p && p.TryGetValue("DEV_PLUGINS", out var d) ? d : null;
        var entry = EntryPath();
        return Entries(dev).Any(e => Same(e, entry));
    }

    /// <summary>Adds or removes the plugin in DEV_PLUGINS (dropping entries of older installs). Returns what happened.</summary>
    public static string SetEnabled(bool on, string? config = null)
    {
        var path = config ?? RuntimeConfigPath();
        var cfg = ReadConfig(path);
        var props = Props(cfg);
        var entries = Entries(props.TryGetValue("DEV_PLUGINS", out var dp) ? dp : null);
        var ours = entries.Where(Ours).ToList();
        if (on)
        {
            var entry = EntryPath();
            if (!File.Exists(entry)) throw new PluginException($"{entry} is not installed (run `vesper link install` first)");
            if (ours.Count == 1 && Same(ours[0], entry)) return "already enabled";
            entries = [.. entries.Where(e => !ours.Contains(e)), entry];
        }
        else
        {
            if (ours.Count == 0) return "already disabled";
            entries = entries.Where(e => !ours.Contains(e)).ToList();
        }
        WriteDevPlugins(path, cfg, entries);
        return on ? "enabled" : "disabled";
    }

    static void WriteDevPlugins(string path, JsonDict cfg, List<string> entries)
    {
        var props = Props(cfg);
        var backup = path + BackupSuffix;
        if (!File.Exists(backup)) File.Copy(path, backup);
        if (entries.Count > 0) props["DEV_PLUGINS"] = string.Join(';', entries);
        else props.Remove("DEV_PLUGINS");
        var text = PyJson.Dumps(cfg, indent: 2) + "\n";
        PyJson.Loads(text); // never write something the runtime cannot parse
        var tmp = path + ".tmp";
        PyText.Write(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Removes the pre-0.2 install (&lt;SE2 install&gt;/VesperLink): its DEV_PLUGINS entry first (an entry whose
    /// file is gone stops the game at startup), then its files. Its old logs stay. Returns what happened.</summary>
    public static List<string> RemoveLegacy()
    {
        var old = LegacyFolder();
        if (old is null) return [];
        if (Running.GamePids().Count > 0) return [$"the old install in {old} stays until the game is closed"];
        try
        {
            var path = RuntimeConfigPath();
            var cfg = ReadConfig(path);
            var props = Props(cfg);
            var entries = Entries(props.TryGetValue("DEV_PLUGINS", out var dp) ? dp : null);
            var keep = entries.Where(e => PyPath.Name(e.Trim()).ToLowerInvariant() != "vesperlink.dll").ToList();
            if (!keep.SequenceEqual(entries)) WriteDevPlugins(path, cfg, keep);
        }
        catch (Exception e) when (e is PluginException or NotFoundException)
        {
            return [$"the old install in {old} stays: could not check the game config ({e.Message})"];
        }
        var removed = LegacyFiles.Where(f => File.Exists(Path.Combine(old, f))).ToList();
        foreach (var f in removed) File.Delete(Path.Combine(old, f));
        if (Directory.Exists(Path.Combine(old, HoloProject)) || File.Exists(Path.Combine(old, HoloProject)))
        {
            Directory.Delete(Path.Combine(old, HoloProject), recursive: true);
            removed.Add(HoloProject);
        }
        return [$"removed the old Vesper Link install from {old} ({string.Join(", ", removed)}; its logs stay)"];
    }

    public static void SetKillSwitch(bool on)
    {
        var flag = Path.Combine(PyPath.Str(Paths.LinkDir()), "disabled");
        if (on)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
            PyText.Write(flag, "Vesper stays off at game start while this file exists.\n");
        }
        else if (File.Exists(flag))
        {
            File.Delete(flag);
        }
    }

    // ------------------------------------------------------------------ build / install

    sealed record Run(int Code, string Stdout, string Stderr);

    static Run Exec(string exe, IEnumerable<string> args, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new PluginException($"cannot start {exe}");
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (timeout is { } t && !p.WaitForExit(t))
        {
            p.Kill(entireProcessTree: true);
            throw new PluginException($"{exe} did not finish within {t.TotalSeconds:0} s");
        }
        p.WaitForExit();
        return new Run(p.ExitCode, so.Result.Replace("\r\n", "\n"), se.Result.Replace("\r\n", "\n"));
    }

    static string Tail(Run r, int n)
    {
        var lines = (r.Stdout + r.Stderr).Trim().Split('\n');
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - n)));
    }

    static string Dotnet() =>
        Which("dotnet") ?? throw new PluginException("the .NET SDK (9 or newer) is needed to build the plugin: https://dotnet.microsoft.com/download");

    /// <summary><c>shutil.which</c>: the first match on PATH (with PATHEXT on Windows), or null.</summary>
    public static string? Which(string name)
    {
        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        foreach (var ext in exts)
        {
            var c = Path.Combine(dir.Trim('"'), name + ext);
            if (File.Exists(c)) return c;
        }
        return null;
    }

    /// <summary>Builds the plugin and its loader from the source checkout against the installed game. Returns the
    /// folder that holds every file the game loads (<c>SE2Vesper/bin/&lt;configuration&gt;</c>).</summary>
    public static string Build(string configuration = "Release", Action<string>? log = null)
    {
        var src = SourceDir() ?? throw new PluginException("building needs a source checkout of SE2-Vesper (SE2Vesper/SE2Vesper.slnx)");
        var dotnet = Dotnet();
        var game = Game2Dir();
        if (!File.Exists(Path.Combine(game, "SpaceEngineers2.dll")))
            throw new PluginException($"{game} does not look like the game's Game2 folder");
        foreach (var project in new[] { Path.Combine(src, "SE2Vesper.csproj"), Path.Combine(src, "Loader", "SE2Vesper.Loader.csproj") })
        {
            string[] args = ["build", project, "-c", configuration, $"-p:Game2Dir={game}", "-nologo", "-v", "q"];
            log?.Invoke("building: " + string.Join(' ', ["dotnet", .. args]));
            var r = Exec(dotnet, args);
            if (r.Code != 0) throw new PluginException($"build failed:\n{Tail(r, 30)}");
        }
        var output = Path.Combine(src, "bin", configuration);
        File.Copy(Path.Combine(src, "Loader", "bin", configuration, EntryDll), Path.Combine(output, EntryDll), overwrite: true);
        var missing = PluginFiles.Where(f => !File.Exists(Path.Combine(output, f))).ToList();
        if (missing.Count > 0) throw new PluginException($"build output {output} lacks {string.Join(", ", missing)}");
        return output;
    }

    /// <summary>Loads the built (or installed) plugin the way the game does, without the game: the loader, the feature
    /// checks and patches against the installed game's assemblies, the pipe. Returns (passed, report).</summary>
    public static (bool Passed, string Report) LoadCheck(string? pluginDir = null, Action<string>? log = null)
    {
        var src = SourceDir() ?? throw new PluginException("the load check needs a source checkout of SE2-Vesper");
        if (Running.GamePids().Count > 0)
            throw new PluginException("close the game first: the check opens the same pipe the running plugin uses");
        var target = pluginDir ?? InstallDir();
        if (!File.Exists(Path.Combine(target, EntryDll))) throw new PluginException($"no {EntryDll} in {target} (build or install first)");
        var dotnet = Dotnet();
        var project = Path.Combine(src, "tools", "LoadCheck", "LoadCheck.csproj");
        var r = Exec(dotnet, ["build", project, "-c", "Release", "-nologo", "-v", "q"]);
        if (r.Code != 0) throw new PluginException($"building the load check failed:\n{Tail(r, 20)}");
        var exe = Path.Combine(src, "tools", "LoadCheck", "bin", "Release", "net9.0", "VesperLink.LoadCheck.dll");
        log?.Invoke($"loading {target} against {Game2Dir()}");
        r = Exec(dotnet, [exe, target, Game2Dir()], TimeSpan.FromSeconds(120));
        return (r.Code == 0, (r.Stdout + r.Stderr).Trim());
    }

    /// <summary>Copies the plugin files (and the holo block's content project) into <see cref="InstallDir"/>.</summary>
    public static List<string> InstallFrom(string fromDir)
    {
        if (Running.GamePids().Count > 0) throw new PluginException("the game is running and holds the plugin files open: close it first");
        var dest = InstallDir();
        Directory.CreateDirectory(dest);
        var copied = new List<string>();
        foreach (var f in PluginFiles)
        {
            CopyFile(Path.Combine(fromDir, f), Path.Combine(dest, f));
            copied.Add(Path.Combine(dest, f));
        }
        foreach (var extra in PdbFiles)
        {
            if (File.Exists(Path.Combine(fromDir, extra))) File.Copy(Path.Combine(fromDir, extra), Path.Combine(dest, extra), true);
            else if (File.Exists(Path.Combine(dest, extra))) File.Delete(Path.Combine(dest, extra)); // a stale pdb would not match
        }
        var holo = Path.Combine(fromDir, HoloProject);
        if (!Exists(holo) && SourceDir() is { } src) holo = Path.Combine(src, "content", HoloProject);
        var destHolo = Path.Combine(dest, HoloProject);
        if (Exists(holo) && !Same(holo, destHolo))
        {
            if (Directory.Exists(destHolo)) TryDeleteTree(destHolo);
            CopyTree(holo, destHolo);
            copied.Add(destHolo);
        }
        return copied;
    }

    static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    static void TryDeleteTree(string d)
    {
        try
        {
            Directory.Delete(d, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // shutil.rmtree(ignore_errors=True)
        }
    }

    // shutil.copy2: the file and its times; a missing source is Python's FileNotFoundError
    static void CopyFile(string from, string to)
    {
        if (!File.Exists(from))
        {
            // Python 3.13's shutil.copy2 on Windows goes through CopyFile2, whose error names no file
            if (!OperatingSystem.IsWindows()) throw new PyFileNotFoundException(from);
            throw new FileNotFoundException(Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(from)))
                ? "[WinError 2] The system cannot find the file specified"
                : "[WinError 3] The system cannot find the path specified");
        }
        File.Copy(from, to, overwrite: true);
        File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
    }

    static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from)) CopyFile(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.EnumerateDirectories(from)) CopyTree(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>Disables, then removes the deployed files (a source checkout's deploy and the pre-0.2 install; the
    /// release zip's folder is left alone: delete it yourself).</summary>
    public static List<string> Uninstall()
    {
        if (Running.GamePids().Count > 0) throw new PluginException("the game is running: close it first");
        var done = new List<string>();
        try
        {
            done.Add(SetEnabled(false));
        }
        catch (Exception e) when (e is PluginException or NotFoundException)
        {
            done.Add($"could not check the game config: {e.Message}");
        }
        var targets = new List<(string Dir, string[] Files)>();
        try
        {
            if (Install.PackagedDir() is null) targets.Add((InstallDir(), [.. PluginFiles, .. PdbFiles]));
        }
        catch (PluginException)
        {
        }
        done.AddRange(RemoveLegacy());
        foreach (var (d, files) in targets)
        {
            var removed = files.Where(f => File.Exists(Path.Combine(d, f))).ToList();
            foreach (var f in removed) File.Delete(Path.Combine(d, f));
            if (Exists(Path.Combine(d, HoloProject)))
            {
                Directory.Delete(Path.Combine(d, HoloProject), recursive: true);
                removed.Add(HoloProject);
            }
            if (removed.Count > 0) done.Add($"removed {string.Join(", ", removed)} from {d}");
        }
        return done;
    }

    // ------------------------------------------------------------------ status

    /// <summary>What <c>vesper link status</c> reports about the files (Python: <c>PluginStatus</c>).</summary>
    public sealed class Status
    {
        public bool Installed;
        public string InstallDir = "";
        public string RuntimeDir = "";
        public bool? Enabled;
        public string? Config;
        public bool KillSwitch;
        public bool GameRunning;
        public object? StatusFile;
        public List<string> Problems = [];

        public JsonDict ToDict() => new()
        {
            ["installed"] = Installed, ["install_dir"] = InstallDir, ["runtime_dir"] = RuntimeDir, ["enabled"] = Enabled,
            ["config"] = Config, ["kill_switch"] = KillSwitch, ["game_running"] = GameRunning, ["status_file"] = StatusFile,
            ["problems"] = Problems.Cast<object?>().ToList(),
        };
    }

    public static Status GetStatus()
    {
        var problems = new List<string>();
        bool? enabled = null;
        string? config = null;
        string? where = null;
        var installed = false;
        try
        {
            where = InstallDir();
            installed = File.Exists(Path.Combine(where, EntryDll));
        }
        catch (PluginException e)
        {
            problems.Add(e.Message);
        }
        try
        {
            config = RuntimeConfigPath();
            enabled = where is not null && IsEnabled();
        }
        catch (Exception e) when (e is PluginException or NotFoundException)
        {
            problems.Add(e.Message);
        }
        var linkDir = PyPath.Str(Paths.LinkDir());
        object? st = null;
        var sf = Path.Combine(linkDir, "status.json");
        if (File.Exists(sf))
        {
            try
            {
                st = PyJson.Loads(PyText.Read(sf));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyJsonDecodeException or DecoderFallbackException)
            {
                st = null;
            }
        }
        if (where is not null && !installed) problems.Add("not built yet: run `vesper link install` (or SE2Vesper/run-game.ps1)");
        var kill = File.Exists(Path.Combine(linkDir, "disabled"));
        if (kill) problems.Add("kill switch on: delete it with `vesper link enable`");
        if (LegacyFolder() is { } old)
            problems.Add($"an old Vesper Link install is still in {old} (not used any more): `vesper link uninstall` removes it");
        return new Status
        {
            Installed = installed, InstallDir = where ?? "", RuntimeDir = linkDir, Enabled = enabled, Config = config,
            KillSwitch = kill, GameRunning = Running.GamePids().Count > 0, StatusFile = st, Problems = problems,
        };
    }
}

/// <summary>Python's FileNotFoundError for a path: "[Errno 2] No such file or directory: 'path'".</summary>
/// <summary>Python's <c>UnicodeDecodeError</c> (a ValueError: the CLI prints it as an error).</summary>
public sealed class PyUnicodeDecodeException(string message) : Exception(message);

public sealed class PyFileNotFoundException(string path)
    : FileNotFoundException($"[Errno 2] No such file or directory: {PyJson.ReprString(PyPath.Str(path))}", path);

/// <summary>Paths as Python's pathlib prints them on Windows: separators made "\", doubled ones and "." parts dropped.</summary>
public static class PyPath
{
    public static string Str(string p)
    {
        if (!OperatingSystem.IsWindows() || p.Length == 0) return p.Length == 0 ? "." : p;
        var s = p.Replace('/', '\\');
        string root = "";
        if (s.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // UNC: \\server\share stays the root
            var parts0 = s[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts0.Length >= 2)
            {
                root = $@"\\{parts0[0]}\{parts0[1]}\";
                s = string.Join('\\', parts0.Skip(2));
            }
        }
        else if (s.Length >= 2 && s[1] == ':')
        {
            root = s[..2];
            s = s[2..];
            if (s.StartsWith('\\'))
            {
                root += "\\";
                s = s.TrimStart('\\');
            }
        }
        else if (s.StartsWith('\\'))
        {
            root = "\\";
            s = s.TrimStart('\\');
        }
        var parts = s.Split('\\', StringSplitOptions.RemoveEmptyEntries).Where(x => x != ".").ToList();
        var body = string.Join('\\', parts);
        var o = root + body;
        return o.Length == 0 ? "." : o;
    }

    /// <summary><c>Path(p).name</c>: the last part ("" for a bare root).</summary>
    public static string Name(string p)
    {
        var s = Str(p);
        if (s == ".") return "";
        var i = s.LastIndexOfAny(['\\', '/']);
        var name = i >= 0 ? s[(i + 1)..] : s;
        return name.Length == 2 && name[1] == ':' ? "" : name;
    }
}

/// <summary>Text files the way Python's <c>read_text</c>/<c>write_text</c> handle them: UTF-8, universal newlines in,
/// the platform's line end out.</summary>
public static class PyText
{
    /// <summary><c>read_text(encoding="utf-8")</c> (<paramref name="sig"/>: "utf-8-sig", a BOM is skipped); "\r\n"
    /// and "\r" become "\n". A missing file is <see cref="PyFileNotFoundException"/>.</summary>
    public static string Read(string path, bool sig = false)
    {
        if (!File.Exists(path))
        {
            if (Directory.Exists(path)) throw new UnauthorizedAccessException($"[Errno 13] Permission denied: {PyJson.ReprString(PyPath.Str(path))}");
            throw new PyFileNotFoundException(path);
        }
        var text = DecodeUtf8(File.ReadAllBytes(path));
        if (sig && text.StartsWith('\uFEFF')) text = text[1..];
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    /// <summary><c>write_text(text, encoding="utf-8")</c>: "\n" becomes the platform's line end. A missing folder is
    /// <see cref="PyFileNotFoundException"/>, like Python's.</summary>
    public static void Write(string path, string text)
    {
        if (Environment.NewLine != "\n") text = text.Replace("\n", Environment.NewLine);
        try
        {
            File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes(text));
        }
        catch (DirectoryNotFoundException)
        {
            throw new PyFileNotFoundException(path);
        }
    }

    static readonly UTF8Encoding Strict = new(false, true);

    /// <summary><c>bytes.decode("utf-8")</c>: invalid bytes are <see cref="PyUnicodeDecodeException"/> with Python's
    /// text (which byte, where, and why), not .NET's.</summary>
    public static string DecodeUtf8(byte[] b)
    {
        try
        {
            return Strict.GetString(b);
        }
        catch (DecoderFallbackException)
        {
            throw new PyUnicodeDecodeException(Utf8Error(b));
        }
    }

    // CPython's UTF-8 decoder: the first bad sequence, from its lead byte to the last byte that still fitted
    static string Utf8Error(byte[] b)
    {
        for (var i = 0; i < b.Length;)
        {
            int c = b[i];
            if (c < 0x80)
            {
                i++;
                continue;
            }
            var need = c is >= 0xC2 and <= 0xDF ? 1 : c is >= 0xE0 and <= 0xEF ? 2 : c is >= 0xF0 and <= 0xF4 ? 3 : 0;
            if (need == 0) return Utf8Message(b, i, i + 1, "invalid start byte");
            for (var k = 1; k <= need; k++)
            {
                if (i + k >= b.Length) return Utf8Message(b, i, b.Length, "unexpected end of data");
                int d = b[i + k];
                var ok = k > 1 || c is not (0xE0 or 0xED or 0xF0 or 0xF4)
                    ? d is >= 0x80 and <= 0xBF
                    : c switch
                    {
                        0xE0 => d is >= 0xA0 and <= 0xBF, // overlong
                        0xED => d is >= 0x80 and <= 0x9F, // surrogates
                        0xF0 => d is >= 0x90 and <= 0xBF, // overlong
                        _ => d is >= 0x80 and <= 0x8F, // past U+10FFFF
                    };
                if (!ok) return Utf8Message(b, i, i + k, "invalid continuation byte");
            }
            i += need + 1;
        }
        return "'utf-8' codec can't decode bytes: invalid data";
    }

    static string Utf8Message(byte[] b, int start, int end, string reason) => end - start == 1
        ? $"'utf-8' codec can't decode byte 0x{b[start]:x2} in position {start}: {reason}"
        : $"'utf-8' codec can't decode bytes in position {start}-{end - 1}: {reason}";
}
