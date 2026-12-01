using System.Diagnostics;
using System.Text.Json;

namespace SE2Launcher.Core.Plugins;

/// <summary>
/// VBind's Space Engineers 2 integration: the Kontrol adapter, a game plugin VBind installs into Game2 and feeds stick
/// input through shared memory. Everything about it comes from VBind's own files (%APPDATA%\VBind\integrations\*):
/// integration.json (launch args, status channel, tested builds) and installed.json (what is in the game folder).
/// The VBind app itself must run for the sticks to reach the game.
/// </summary>
public sealed class VBindPlugin : ILaunchPlugin
{
    public const string GameDirToken = "{game_dir}";

    public string Id => "vbind";

    public string Name => "VBind controllers";

    public string Description => "Analog 6-DoF flight from your sticks, through VBind and the Kontrol adapter.";

    public sealed record Integration(string Id, string Dir, JsonElement Def);

    public static string AppExe(IMachine m) => Path.Combine(m.LocalAppData, "VBind", "vbind-app.exe");

    public static string CliExe(IMachine m) => Path.Combine(m.LocalAppData, "VBind", "vbind.exe");

    /// <summary>The integration for app 1133870, whatever VBind named it.</summary>
    public static Integration? FindIntegration(IMachine m)
    {
        string root = Path.Combine(m.RoamingAppData, "VBind", "integrations");
        if (!Directory.Exists(root))
            return null;
        foreach (string dir in Directory.EnumerateDirectories(root).Order())
        {
            if (Json.Load(Path.Combine(dir, "integration.json")) is { } def && def.Long("/game/steam_app_id") == Steam.Se2AppId)
                return new Integration(def.Str("/id") ?? Path.GetFileName(dir), dir, def);
        }
        return null;
    }

    /// <summary>The plugin DLLs named in the integration's -plugins: launch argument.</summary>
    public static IReadOnlyList<string> EntryDlls(JsonElement def, GameInstall game)
    {
        if (Json.Pointer(def, "/launch/args") is not { ValueKind: JsonValueKind.Array } args)
            return [];
        foreach (var a in args.EnumerateArray())
        {
            string s = a.GetString() ?? "";
            if (s.StartsWith("-plugins:", StringComparison.OrdinalIgnoreCase))
            {
                return s["-plugins:".Length..].Replace(GameDirToken, game.Root)
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
        }
        return [];
    }

    public static bool VBindRunning(IMachine m) => m.Processes("vbind-app").Count > 0;

    public PluginReport Inspect(LauncherContext ctx, GameState game, bool selected)
    {
        var m = ctx.Machine;
        var integ = FindIntegration(m);
        if (integ is null)
        {
            var none = new PluginReport { Id = Id };
            none.Notes.Add(new Note(Level.Error, File.Exists(AppExe(m))
                ? "VBind has no Space Engineers 2 integration: ask your agent to add it in VBind"
                : "VBind is not installed"));
            return none;
        }

        var def = integ.Def;
        var entries = EntryDlls(def, ctx.Game);
        var installed = Json.Load(Path.Combine(integ.Dir, "installed.json"));
        var files = installed is { } inst && Json.Pointer(inst, "/files") is { ValueKind: JsonValueKind.Array } fl
            ? fl.EnumerateArray().Select(f => f.Str("/path")).OfType<string>().ToList()
            : [];
        bool inGame = installed is not null && entries.Count > 0 && entries.All(File.Exists) && files.All(File.Exists);

        var r = new PluginReport
        {
            Id = Id,
            EntryDll = inGame ? string.Join(';', entries) : null,
            Version = def.Str("/source/version"),
        };

        if (entries.Count == 0)
        {
            r.Notes.Add(new Note(Level.Error, "The VBind integration has no -plugins: launch setting"));
            return r;
        }
        if (!inGame)
        {
            r.Notes.Add(new Note(Level.Error, "The adapter is not installed in the game"));
            r.Actions.Add(new PluginAction("install", "Install adapter", NeedsGameClosed: true, Primary: true));
        }
        else
        {
            string? installedBuild = installed!.Value.Str("/build_id");
            string adapter = r.Version is { } v ? $"Kontrol adapter {v}" : "Kontrol adapter";
            if (installedBuild is not null && ctx.Game.BuildId is not null && installedBuild != ctx.Game.BuildId)
            {
                r.Notes.Add(new Note(Level.Warn, $"{adapter} installed for game build {installedBuild}; the game is now {ctx.Game.BuildId}"));
                r.Actions.Add(new PluginAction("install", "Reinstall adapter", NeedsGameClosed: true));
            }
            else
            {
                r.Notes.Add(new Note(Level.Ok, $"{adapter} installed"));
            }
            if (ctx.Game.BuildId is { } build && Json.Pointer(def, "/game/tested_builds") is { ValueKind: JsonValueKind.Array } tested
                && !tested.EnumerateArray().Any(t => t.ToString() == build))
            {
                r.Notes.Add(new Note(Level.Warn, $"Not tested with game build {build}: a game update can stop it until the adapter is updated"));
            }
        }

        if (VBindRunning(m))
        {
            string profile = ActiveProfile(m) is { } p ? $" - profile {p}" : "";
            r.Notes.Add(new Note(Level.Ok, $"VBind is running{profile}"));
        }
        else if (File.Exists(AppExe(m)))
        {
            r.Notes.Add(new Note(Level.Info, selected ? "VBind is not running: it starts with the game" : "VBind is not running"));
            r.Actions.Add(new PluginAction("start-vbind", "Start VBind"));
        }
        else
        {
            r.Notes.Add(new Note(Level.Error, "VBind is not installed, so the sticks cannot reach the game"));
        }

        r.Live = game.Running ? LiveStatus(m, def, game) : null;
        return r;
    }

    private static Note? LiveStatus(IMachine m, JsonElement def, GameState game)
    {
        if (Json.Pointer(def, "/channels/status") is not { ValueKind: JsonValueKind.Object } ch)
            return null;
        string name = ch.Str("/shared_memory") ?? "";
        int size = (int)(ch.Long("/size") ?? 512);
        var doc = Json.FromChannel(m.ReadSharedMemory(name, size));
        if (doc is not { } d)
        {
            return game.Uptime(m.Now) is { TotalSeconds: < 90 }
                ? new Note(Level.Info, "Waiting for the adapter to start")
                : new Note(Level.Info, "Adapter not loaded in this game session");
        }
        string? state = d.Str(ch.Str("/state") ?? "/state");
        long staleAfter = ch.Long("/stale_after_ms") ?? 5000;
        if (ch.Str("/updated_ms") is { } up && d.Long(up) is { } t && m.Now.ToUnixTimeMilliseconds() - t > staleAfter)
            return new Note(Level.Info, "Adapter idle");
        bool ok = Json.Pointer(ch, "/ok_states") is { ValueKind: JsonValueKind.Array } oks
                  && oks.EnumerateArray().Any(o => string.Equals(o.GetString(), state, StringComparison.OrdinalIgnoreCase));
        if (ok)
            return new Note(Level.Ok, "Adapter active: sticks drive the cockpit");
        var msgs = Json.Pointer(ch, "/messages") is { ValueKind: JsonValueKind.Array } ms
            ? ms.EnumerateArray().Select(p => d.Str(p.GetString() ?? "")).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
            : [];
        string text = $"Adapter: {Humanize(state ?? "unknown")}" + (msgs.Count > 0 ? $" - {string.Join(". ", msgs)}" : "");
        return new Note(state is not null && state.Contains("error", StringComparison.OrdinalIgnoreCase) ? Level.Error : Level.Info, text);
    }

    /// <summary>"WaitingForCockpit" -> "waiting for cockpit".</summary>
    internal static string Humanize(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in s)
        {
            if (char.IsUpper(c) && sb.Length > 0)
                sb.Append(' ');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string? ActiveProfile(IMachine m) =>
        Json.Load(Path.Combine(m.RoamingAppData, "VBind", "settings.json"))?.Str("/active_profile");

    public async Task PrepareLaunchAsync(LauncherContext ctx, Action<string> log, CancellationToken ct)
    {
        if (VBindRunning(ctx.Machine) || !File.Exists(AppExe(ctx.Machine)))
            return;
        StartVBind(ctx.Machine, log);
        // give it a moment to open the input frame before the game's adapter looks for it
        for (int i = 0; i < 20 && !VBindRunning(ctx.Machine); i++)
            await Task.Delay(250, ct);
    }

    public async Task RunActionAsync(string actionId, LauncherContext ctx, Action<string> log, CancellationToken ct)
    {
        switch (actionId)
        {
            case "start-vbind":
                StartVBind(ctx.Machine, log);
                break;
            case "install":
                var integ = FindIntegration(ctx.Machine) ?? throw new CommandFailed("VBind has no Space Engineers 2 integration");
                await CommandRunner.RunAsync(CliExe(ctx.Machine), ["integration", "install", integ.Id], null, log, ct);
                break;
            default:
                throw new ArgumentException($"unknown action {actionId}");
        }
    }

    private static void StartVBind(IMachine m, Action<string> log)
    {
        string exe = AppExe(m);
        if (!File.Exists(exe))
            throw new CommandFailed($"VBind is not installed ({exe})");
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
        log("Started VBind");
    }
}
