using System.Diagnostics;
using System.Text.Json;

namespace SE2Launcher.Core.Plugins;

/// <summary>
/// SE2 Vesper (this repo's SE2Vesper/, laid out like the PrototypeEngineers prototypes). `vesper.cmd link install`
/// builds it and deploys it to SE2Vesper/bin/Deploy (or SE2_VESPER_PLUGIN): SE2Vesper.Loader.dll is what the game
/// loads, and Vesper herself (her DLLs next to it) runs inside the plugin. While the game runs, the plugin writes
/// status.json and its logs to its runtime folder, %APPDATA%\SpaceEngineers2\Vesper (or SE2_VESPER_LINK); the kill
/// switch file lives there too. Her settings page, while she is up, is named in settings_page.json in her data folder
/// (~/.se2-vesper or SE2_VESPER_HOME).
/// </summary>
public sealed class VesperLinkPlugin : ILaunchPlugin
{
    /// <summary>The plugin: the loader the game loads, the plugin, Harmony.</summary>
    public static readonly string[] PluginFiles = ["SE2Vesper.Loader.dll", "SE2Vesper.dll", "0Harmony.dll"];

    /// <summary>Vesper herself, inside the plugin: her assemblies, NAudio (sound), sherpa-onnx and onnxruntime (speech).
    /// Without them the plugin still loads and she stays off.</summary>
    public static readonly string[] CompanionFiles =
    [
        "Vesper.Companion.dll", "Vesper.Voice.dll", "Vesper.Core.dll", "NAudio.Core.dll", "NAudio.Wasapi.dll",
        "System.Numerics.Tensors.dll", "sherpa-onnx.dll", "sherpa-onnx-c-api.dll", "onnxruntime.dll",
    ];

    /// <summary>Every file a deploy holds (the plugin's first).</summary>
    public static readonly string[] Files = [.. PluginFiles, .. CompanionFiles];

    public string Id => "vesper-link";

    public string Name => "Vesper";

    public string Description => "The ship AI in game: her voice and HUD, holo tables, drone missions, and the link your coding agent uses.";

    /// <summary>The plugin files the game loads.</summary>
    public static string? PluginDir(LauncherContext ctx) =>
        ctx.Machine.Env("SE2_VESPER_PLUGIN") is { Length: > 0 } d ? Path.GetFullPath(d)
        : ctx.RepoRoot is { } repo ? Path.Combine(repo, "SE2Vesper", "bin", "Deploy")
        : null;

    /// <summary>What the running plugin writes: status.json, logs, the kill switch.</summary>
    public static string RuntimeDir(LauncherContext ctx) =>
        ctx.Machine.Env("SE2_VESPER_LINK") is { Length: > 0 } d ? Path.GetFullPath(d)
        : Path.Combine(ctx.Machine.RoamingAppData, "SpaceEngineers2", "Vesper");

    public static string? BuildDir(string? repo) =>
        repo is null ? null : Path.Combine(repo, "SE2Vesper", "bin", "Release");

    public PluginReport Inspect(LauncherContext ctx, GameState game, bool selected)
    {
        string? dir = PluginDir(ctx);
        string runtime = RuntimeDir(ctx);
        string? entry = dir is null ? null : Path.Combine(dir, PluginFiles[0]);
        bool installed = dir is not null && PluginFiles.All(f => File.Exists(Path.Combine(dir, f)));
        bool haveRepo = ctx.RepoRoot is not null && File.Exists(Path.Combine(ctx.RepoRoot, "SE2Vesper", "SE2Vesper.slnx"));

        var r = new PluginReport
        {
            Id = Id,
            EntryDll = installed ? entry : null,
            Version = installed ? FileVersion(Path.Combine(dir!, "SE2Vesper.dll")) : null,
        };

        if (!installed)
        {
            r.Notes.Add(new Note(Level.Error, haveRepo ? "Not built yet" : "Not found: run the release's launch.cmd instead, or set SE2_VESPER_PLUGIN"));
            if (haveRepo)
                r.Actions.Add(new PluginAction("install", "Build", NeedsGameClosed: true, Primary: true));
            return r;
        }

        DateTime installedAt = PluginFiles.Select(f => File.GetLastWriteTime(Path.Combine(dir!, f))).Max();
        r.Notes.Add(new Note(Level.Ok, $"Built {Ago(installedAt, ctx.Machine.Now)}"));
        if (CompanionFiles.Where(f => !File.Exists(Path.Combine(dir!, f))).ToList() is { Count: > 0 } missing)
            r.Notes.Add(new Note(Level.Warn, $"Vesper herself is missing from this deploy ({string.Join(", ", missing)}): she stays off in game"
                                             + (haveRepo ? " until you Rebuild" : "")));
        if (File.Exists(Path.Combine(ctx.Game.Root, "VesperLink", "VesperLink.dll")))
            r.Notes.Add(new Note(Level.Info, "The old Vesper Link install is still in the game folder: Rebuild removes it"));

        if (haveRepo && NewerBuild(BuildDir(ctx.RepoRoot)!, dir!) is { } built)
        {
            r.Notes.Add(new Note(Level.Info, $"A newer build from {Ago(built, ctx.Machine.Now)} is ready to deploy"));
            r.Actions.Add(new PluginAction("install", "Update", NeedsGameClosed: true, Primary: true));
        }
        else if (haveRepo)
        {
            r.Actions.Add(new PluginAction("install", "Rebuild", NeedsGameClosed: true));
        }

        if (File.Exists(Path.Combine(runtime, "disabled")))
        {
            r.Notes.Add(new Note(Level.Warn, "Kill switch is on: it loads but stays idle"));
            r.Actions.Add(new PluginAction("kill-switch-off", "Turn kill switch off"));
        }

        if (InDevPlugins(ctx.Game.RuntimeConfig, entry!))
        {
            r.Notes.Add(new Note(Level.Warn, "Also always-on in the game's config (DEV_PLUGINS): it loads even when switched off here"));
            if (haveRepo)
                r.Actions.Add(new PluginAction("dev-plugins-off", "Remove from game config", NeedsGameClosed: true));
        }

        // Vesper herself: up in the game (her settings page), or a companion outside it (`vesper companion run`)
        if (SettingsPage(ctx.Machine) is not null)
        {
            r.Notes.Add(new Note(Level.Ok, "Vesper is up (F3 to talk, ScrollLock to type)"));
            r.Actions.Add(new PluginAction("open-settings", "Her settings page"));
        }
        else if (CompanionPid(ctx.Machine) is { } pid && pid != game.Pid)
        {
            r.Notes.Add(new Note(Level.Info, "Vesper is running outside the game (vesper companion run): she stays off in game while it runs"));
        }

        r.Live = game.Running ? LiveStatus(ctx, runtime, game, selected) : null;
        return r;
    }

    private static Note? LiveStatus(LauncherContext ctx, string runtime, GameState game, bool selected)
    {
        var st = Json.Load(Path.Combine(runtime, "status.json"));
        if (st is { } s && s.Long("/pid") is { } pid && (pid == game.Pid || ctx.Machine.IsAlive((int)pid)))
        {
            if (s.Bool("/world_loaded") == true)
            {
                string world = s.Str("/world") is { Length: > 0 } w ? $" to \"{w}\"" : "";
                int missions = Json.Pointer(s, "/missions") is { ValueKind: JsonValueKind.Array } m
                    ? m.EnumerateArray().Count(x => x.Str("/state") is "starting" or "running" or "paused" or "returning")
                    : 0;
                return new Note(Level.Ok, $"Linked{world}" + (missions > 0 ? $" - {missions} mission{(missions == 1 ? "" : "s")} running" : ""));
            }
            return new Note(Level.Ok, "Loaded - waiting for a world");
        }
        var up = game.Uptime(ctx.Machine.Now);
        if (up is { TotalSeconds: < 90 })
            return new Note(Level.Info, "Waiting for the plugin to start");
        string? err = LastFailure(runtime, game.StartedAt);
        if (err is not null)
            return new Note(Level.Error, err);
        return selected
            ? new Note(Level.Warn, "Not loaded in this game session")
            : new Note(Level.Info, "Not loaded in this game session");
    }

    /// <summary>Why the plugin is off this session, from its logs written since the game started: the loader's
    /// (it could not load the plugin) or the newest plugin log (the link could not start).</summary>
    private static string? LastFailure(string runtime, DateTimeOffset? since)
    {
        try
        {
            if (!Directory.Exists(runtime))
                return null;
            bool Fresh(FileInfo f) => since is not { } s || f.LastWriteTime >= s.LocalDateTime;
            var loader = new FileInfo(Path.Combine(runtime, "loader.log"));
            if (loader.Exists && Fresh(loader) && Contains(loader.FullName, "failed to load"))
                return "Failed to load this session (see loader.log)";
            var newest = new DirectoryInfo(runtime).GetFiles("Vesper_*.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (newest is not null && Fresh(newest) && Contains(newest.FullName, "failed to start"))
                return $"Failed to start this session (see {newest.Name})";
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool Contains(string path, string text)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var rd = new StreamReader(fs);
        string? line;
        while ((line = rd.ReadLine()) is not null)
        {
            if (line.Contains(text, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>The build output's time when it differs from what is installed and is newer.</summary>
    internal static DateTime? NewerBuild(string buildDir, string installDir)
    {
        DateTime? newest = null;
        foreach (string f in Files)
        {
            var b = new FileInfo(Path.Combine(buildDir, f));
            var i = new FileInfo(Path.Combine(installDir, f));
            if (!b.Exists)
                return null;
            if (!i.Exists || b.Length != i.Length || b.LastWriteTimeUtc > i.LastWriteTimeUtc.AddSeconds(2))
            {
                if (i.Exists && b.LastWriteTimeUtc < i.LastWriteTimeUtc)
                    continue;
                newest = newest is { } n && n > b.LastWriteTime ? n : b.LastWriteTime;
            }
        }
        return newest;
    }

    internal static bool InDevPlugins(string runtimeConfig, string entry)
    {
        var cfg = Json.Load(runtimeConfig);
        string? dev = cfg?.Str("/runtimeOptions/configProperties/DEV_PLUGINS");
        if (dev is null)
            return false;
        return dev.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Any(e => Path.GetFileName(e.Trim()) is var name
                      && (name.Equals(PluginFiles[0], StringComparison.OrdinalIgnoreCase) || name.Equals("VesperLink.dll", StringComparison.OrdinalIgnoreCase))
                      || SamePath(e.Trim(), entry));
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Her data folder (SE2_VESPER_HOME or ~/.se2-vesper): settings, settings_page.json, companion.pid.</summary>
    public static string? CompanionHome(IMachine m) =>
        m.Env("SE2_VESPER_HOME") is { Length: > 0 } h ? h
        : m.Env("USERPROFILE") is { Length: > 0 } u ? Path.Combine(u, ".se2-vesper") : null;

    /// <summary>The pid in companion.pid while that process is alive (the game's when she runs in it), or null.</summary>
    public static int? CompanionPid(IMachine m)
    {
        if (CompanionHome(m) is not { } home)
            return null;
        var j = Json.Load(Path.Combine(home, "companion.pid"));
        return j?.Long("/pid") is { } pid && m.IsAlive((int)pid) ? (int)pid : null;
    }

    /// <summary>Her settings page while she is up: the URL in settings_page.json, when the process that serves it is
    /// alive and the page is on this PC; else null.</summary>
    public static string? SettingsPage(IMachine m)
    {
        if (CompanionHome(m) is not { } home)
            return null;
        var j = Json.Load(Path.Combine(home, "settings_page.json"));
        if (j?.Str("/url") is not { } url || !url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal))
            return null;
        return j?.Long("/pid") is { } pid && m.IsAlive((int)pid) ? url : null;
    }

    public async Task RunActionAsync(string actionId, LauncherContext ctx, Action<string> log, CancellationToken ct)
    {
        switch (actionId)
        {
            case "install":
                await Vesper(ctx, "link install --no-enable", log, ct);
                break;
            case "dev-plugins-off":
                await Vesper(ctx, "link disable", log, ct);
                break;
            case "open-settings":
                string url = SettingsPage(ctx.Machine) ?? throw new CommandFailed("her settings page is not up (is the game running with Vesper?)");
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
                log("Opened her settings page");
                break;
            case "kill-switch-off":
                File.Delete(Path.Combine(RuntimeDir(ctx), "disabled"));
                log("Kill switch off: Vesper is active from the next game start");
                break;
            default:
                throw new ArgumentException($"unknown action {actionId}");
        }
    }

    /// <summary>The checkout's vesper command (vesper.cmd: builds vesper.exe when its sources changed, then runs it).
    /// <paramref name="args"/> are plain words: no quoting needed.</summary>
    private static Task Vesper(LauncherContext ctx, string args, Action<string> log, CancellationToken ct)
    {
        string shim = Path.Combine(ctx.RepoRoot ?? throw new CommandFailed("needs the SE2-Vesper checkout"), "vesper.cmd");
        if (!File.Exists(shim))
            throw new CommandFailed($"{shim} not found: this checkout has no vesper command");
        return CommandRunner.RunAsync("cmd.exe", CmdLine(shim, args), $"vesper.cmd {args}", ctx.RepoRoot, log, ct);
    }

    /// <summary>cmd.exe's command line for a batch file and its arguments. /s: cmd drops the outer quotes and keeps
    /// the ones around the path, whatever characters it holds (spaces, parentheses, ampersands).</summary>
    internal static string CmdLine(string batch, string args) => $"/d /s /c \"\"{batch}\" {args}\"";

    private static string? FileVersion(string path)
    {
        var v = FileVersionInfo.GetVersionInfo(path);
        return v.ProductVersion?.Split('+')[0] ?? v.FileVersion;
    }

    internal static string Ago(DateTime t, DateTimeOffset now)
    {
        var d = now.LocalDateTime - t;
        if (d.TotalMinutes < 1)
            return "just now";
        if (d.TotalHours < 1)
            return $"{(int)d.TotalMinutes} min ago";
        if (t.Date == now.LocalDateTime.Date)
            return $"today {t:HH:mm}";
        if (t.Date == now.LocalDateTime.Date.AddDays(-1))
            return $"yesterday {t:HH:mm}";
        return t.ToString("d MMM HH:mm");
    }
}
