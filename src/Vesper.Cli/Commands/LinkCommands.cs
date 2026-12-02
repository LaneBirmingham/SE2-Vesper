using System.Diagnostics;
using Vesper.Cli.Args;
using Vesper.Core;
using Vesper.Core.Json;
using Vesper.Core.Link;

namespace Vesper.Cli.Commands;

/// <summary><c>vesper link</c> (install, enable and check the Vesper Link plugin) and <c>vesper launcher</c>.</summary>
internal static class LinkCommands
{
    public static void Register(SubParsers sub)
    {
        var g = Cli.Group(sub, "link", "install, enable and check the Vesper Link game plugin (live ship control)");
        Cli.Action(g, "status", Status, "is the plugin installed, enabled, loaded and connected");
        var sp = Cli.Action(g, "build", Build, "build the plugin from this checkout against the installed game");
        sp.Add("--configuration", @default: "Release");
        sp = Cli.Action(g, "check", Check, "offline load check against the installed game (no game start): binding, hook, pipe");
        sp.Add("--built", kind: ArgKind.StoreTrue, help: "build first and check the build output instead of the install");
        sp.Add("--dir", help: "check the plugin files in this folder");
        sp = Cli.Action(g, "install", InstallCmd, "build the plugin, deploy it to SE2Vesper/bin/Deploy and enable it in the " +
                                                  "game's config (the game must be closed)");
        sp.Add("--configuration", @default: "Release");
        sp.Add("--from-dir", help: "install prebuilt files from this folder instead of building");
        sp.Add("--no-enable", kind: ArgKind.StoreTrue, help: "copy the files only");
        Cli.Action(g, "enable", Enable, "load the plugin at game start (edits DEV_PLUGINS in the game's runtimeconfig, with a backup)");
        sp = Cli.Action(g, "disable", Disable, "stop loading the plugin at game start");
        sp.Add("--soft", kind: ArgKind.StoreTrue, help: "keep it registered but inert (kill switch file)");
        Cli.Action(g, "uninstall", Uninstall, "disable and remove the plugin");
        Cli.Action(g, "autoload", Autoload, "testing: the next main menu presses Continue by itself (once)");

        const string desc = "open the SE2 Launcher app: start the game with Vesper Link and VBind controllers, without editing game files";
        sp = sub.Add("launcher", desc, desc);
        sp.SetDefault("fn", (CommandFn)Launcher.Run);
        sp.Add("--build-only", kind: ArgKind.StoreTrue, help: "build (publish to launcher/dist) without opening it");
        sp.Add("--rebuild", kind: ArgKind.StoreTrue, help: "publish again even if it looks up to date");
    }

    static void Status(ArgValues a, Cli cli)
    {
        var st = Plugin.GetStatus();
        var data = st.ToDict();
        object? alive = null;
        try
        {
            using var c = cli.NewLink();
            alive = c.Call("link.status");
            data["live"] = alive;
        }
        catch (LinkNotConnectedException e)
        {
            data["live"] = null;
            data["live_error"] = e.Message;
        }
        catch (LinkException e)
        {
            data["live_error"] = e.Message;
        }
        var problems = st.Problems;
        if (Py.Truthy(alive) && st.Enabled != true)
            // loaded from the -plugins: launch argument (SE2 Launcher): DEV_PLUGINS is not needed. Only the text
            // drops that problem; the JSON keeps the full list.
            problems = problems.Where(p => !p.StartsWith("installed but not enabled", StringComparison.Ordinal)).ToList();
        var enabled = st.Enabled is null ? "unknown"
            : st.Enabled == true ? "yes (game config)"
            : Py.Truthy(alive) ? "loaded from the launch arguments (launch.cmd, SE2 Launcher, Prototype Hub)"
            : "no (start the game with launch.cmd or SE2Vesper/run-game.ps1, or `vesper link enable`)";
        var lines = new List<string>
        {
            $"plugin: {(st.Installed ? "ready" : "not built")} ({st.InstallDir})",
            $"runtime files and logs: {st.RuntimeDir}",
            $"enabled: {enabled}",
            $"game: {(st.GameRunning ? "running" : "not running")}",
        };
        if (Py.Truthy(alive))
        {
            var world = Py.Or(Py.Get(alive, "world"), "-");
            lines.Add($"link: connected, v{Py.Str(Py.Get(alive, "version"))}, world loaded: {Py.Str(Py.Get(alive, "world_loaded"))} " +
                      $"({Py.Str(world)}), simulating: {Py.Str(Py.Get(alive, "simulating"))}");
            foreach (var (k, v) in Py.Pairs(Py.Or(Py.Get(alive, "bindings"), new JsonDict())))
                lines.Add($"  {k}: {Py.Str(v)}");
            foreach (var m in Py.Items(Py.Or(Py.Get(alive, "missions"), new List<object?>())))
                lines.Add(($"  mission {Py.Str(Py.Item(m, "id"))} {Py.Str(Py.Item(m, "state"))}: {Py.Str(Py.Or(Py.Get(m, "activity"), ""))} " +
                           $"{Py.Str(Py.Or(Py.Get(m, "progress"), ""))}").TrimEnd());
            if (Py.Get(alive, "perf") is { } perf && Py.Truthy(perf))
            {
                lines.Add("plugin timings (last 10 s; ms):  calls  avg  max  >2ms  >8ms");
                foreach (var (k, w) in Py.Pairs(perf).OrderBy(x => x.Key, StringComparer.Ordinal))
                    lines.Add($"  {Py.FormatValue(k, "<28")} {Py.FormatValue(Py.Item(w, "count"), "6")} {Py.F(Py.Item(w, "avg_ms"), 6, 3)} " +
                              $"{Py.F(Py.Item(w, "max_ms"), 6, 2)} {Py.FormatValue(Py.Item(w, "over2_ms"), "5")} {Py.FormatValue(Py.Item(w, "over8_ms"), "5")}");
                if (Py.Get(alive, "gc") is { } gc && Py.Truthy(gc))
                    lines.Add($"  garbage collections: gen0 {Py.Str(Py.Item(gc, "gen0"))}, gen1 {Py.Str(Py.Item(gc, "gen1"))}, " +
                              $"gen2 {Py.Str(Py.Item(gc, "gen2"))}, paused {Py.Str(Py.Item(gc, "pause_ms"))} ms " +
                              $"(last pause {Py.Str(Py.Item(gc, "max_pause_ms"))} ms)");
            }
        }
        else
        {
            lines.Add($"link: {Py.Str(Py.Get(data, "live_error", "not connected"))}");
        }
        lines.AddRange(problems.Select(p => $"! {p}"));
        cli.Emit(data, string.Join("\n", lines));
    }

    static void Build(ArgValues a, Cli cli)
    {
        var built = Plugin.Build(a.Str("configuration")!, cli.Log);
        cli.Emit(new JsonDict { ["output"] = built }, $"built {built}");
    }

    static void Check(ArgValues a, Cli cli)
    {
        var target = a.Str("dir") is { } d ? PyPath.Norm(d) : null;
        if (a.Flag("built")) target = Plugin.Build(log: cli.Log);
        var (ok, report) = Plugin.LoadCheck(target, cli.Log);
        cli.Emit(new JsonDict { ["passed"] = ok, ["report"] = report }, report);
        if (!ok) throw new PluginException("load check failed: the plugin would stay off in this game build (see above)");
    }

    static void InstallCmd(ArgValues a, Cli cli)
    {
        var src = a.Str("from_dir") is { } from ? PyPath.Norm(from) : Plugin.Build(a.Str("configuration")!, cli.Log);
        var copied = Plugin.InstallFrom(src);
        var msg = new List<string> { $"installed {copied.Count} files to {Plugin.InstallDir()}" };
        msg.AddRange(Plugin.RemoveLegacy());
        var noEnable = a.Flag("no_enable");
        if (!noEnable)
        {
            msg.Add(Plugin.SetEnabled(true) + $" in {Plugin.RuntimeConfigPath()}");
            Plugin.SetKillSwitch(false);
        }
        msg.Add(noEnable
            ? "not enabled: run `vesper link enable` (game closed) to load it at the next game start"
            : "start the game to load it; check with `vesper link status`");
        cli.Emit(new JsonDict { ["installed"] = Py.List(copied), ["enabled"] = !noEnable }, string.Join("\n", msg));
    }

    static void Enable(ArgValues a, Cli cli)
    {
        var what = Plugin.SetEnabled(true);
        Plugin.SetKillSwitch(false);
        cli.Emit(new JsonDict { ["result"] = what }, $"{what} ({Plugin.RuntimeConfigPath()}); takes effect at the next game start");
    }

    static void Disable(ArgValues a, Cli cli)
    {
        if (a.Flag("soft"))
        {
            Plugin.SetKillSwitch(true);
            cli.Emit(new JsonDict { ["result"] = "kill switch on" }, "kill switch on: the plugin stays inert from the next game start");
            return;
        }
        var what = Plugin.SetEnabled(false);
        cli.Emit(new JsonDict { ["result"] = what }, $"{what}; takes effect at the next game start");
    }

    /// <summary>Testing aid: the next time the main menu opens, it presses Continue by itself (once).</summary>
    static void Autoload(ArgValues a, Cli cli)
    {
        var f = Path.Combine(PyPath.Norm(Paths.LinkDir()), "autoload");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        PyPath.WriteText(f, "continue\n");
        cli.Emit(new JsonDict { ["file"] = f }, $"the next main menu continues the latest world by itself ({f})");
    }

    static void Uninstall(ArgValues a, Cli cli)
    {
        var done = Plugin.Uninstall();
        cli.Emit(new JsonDict { ["done"] = Py.List(done) }, string.Join("\n", done));
    }
}

/// <summary>
/// The SE2 Launcher desktop app (<c>launcher/</c> in a source checkout). It starts the game
/// through Steam with the chosen plugins on the game's own -plugins: launch argument (Vesper Link plus VBind's Kontrol
/// adapter), so nothing in the game folder changes. <c>vesper launcher</c> publishes it to launcher/dist when the
/// sources are newer than the last publish, then opens it.
/// </summary>
public static class Launcher
{
    public const string Exe = "SE2Launcher.exe";

    public static string? SourceDir() =>
        Install.RepoRoot() is { } r && File.Exists(Path.Combine(r, "launcher", "SE2Launcher.slnx")) ? Path.Combine(r, "launcher") : null;

    public static string DistDir(string src) => Path.Combine(src, "dist");

    static DateTime NewestSource(string src)
    {
        var newest = DateTime.MinValue;
        var root = Path.Combine(src, "src");
        if (Directory.Exists(root))
        {
            foreach (var p in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var parts = Path.GetRelativePath(src, p).Split(Path.DirectorySeparatorChar);
                if (parts.Contains("bin") || parts.Contains("obj")) continue;
                if (Path.GetExtension(p) is ".cs" or ".xaml" or ".csproj" or ".manifest" or ".ico")
                    newest = Max(newest, File.GetLastWriteTimeUtc(p));
            }
        }
        // its build settings, and the repo's version.props they import
        foreach (var props in new[] { Path.Combine(src, "Directory.Build.props"), Path.Combine(src, "..", "version.props") })
            if (File.Exists(props)) newest = Max(newest, File.GetLastWriteTimeUtc(props));
        return newest;
    }

    static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    public static bool NeedsPublish(string src)
    {
        var exe = Path.Combine(DistDir(src), Exe);
        return !File.Exists(exe) || File.GetLastWriteTimeUtc(exe) < NewestSource(src);
    }

    public static string Publish(Action<string>? log = null)
    {
        var src = SourceDir() ?? throw new PluginException("the launcher needs a source checkout of SE2-Vesper (launcher/SE2Launcher.slnx)");
        var dotnet = Plugin.Which("dotnet") ?? throw new PluginException(
            "the .NET SDK (9 or newer) is needed to build the launcher: https://dotnet.microsoft.com/download");
        var output = DistDir(src);
        string[] args = ["publish", Path.Combine(src, "src", "SE2Launcher", "SE2Launcher.csproj"), "-c", "Release", "-o", output, "-nologo", "-v", "q"];
        log?.Invoke("publishing: " + string.Join(' ', ["dotnet", .. args]));
        var psi = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var x in args) psi.ArgumentList.Add(x);
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            var lines = (so.Result + se.Result).Replace("\r\n", "\n").Trim().Split('\n');
            var tail = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 30)));
            if (tail.Contains("being used by another process")) throw new PluginException("the launcher is open: close it, then run this again");
            throw new PluginException($"launcher build failed:\n{tail}");
        }
        var exe = Path.Combine(output, Exe);
        File.SetLastWriteTimeUtc(exe, DateTime.UtcNow); // newer than every source, so the next run skips the publish
        return exe;
    }

    internal static void Run(ArgValues a, Cli cli)
    {
        var src = SourceDir() ?? throw new PluginException("the launcher needs a source checkout of SE2-Vesper (launcher/SE2Launcher.slnx)");
        var exe = Path.Combine(DistDir(src), Exe);
        var built = false;
        if (a.Flag("rebuild") || NeedsPublish(src))
        {
            exe = Publish(cli.Log);
            built = true;
        }
        if (a.Flag("build_only"))
        {
            cli.Emit(new JsonDict { ["exe"] = exe, ["built"] = built }, $"{(built ? "built" : "up to date")}: {exe}");
            return;
        }
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
        cli.Emit(new JsonDict { ["exe"] = exe, ["built"] = built, ["opened"] = true }, $"opened {exe}");
    }
}
