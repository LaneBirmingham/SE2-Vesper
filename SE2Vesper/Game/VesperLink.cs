using System.Reflection;
using HarmonyLib;
using SE2Core;
using SE2Vesper.Hosting;
using SE2Vesper.Link;

namespace SE2Vesper.Game;

/// <summary>
/// The running link: the pipe server the vesper CLI talks to, the link host (missions, holo tables, HUD state), the
/// game binding, and Vesper herself (the companion, in process: <see cref="GameCompanion"/>). Started by the plugin's
/// pump once the features are installed; ticked by the "Vesper Link" feature's postfix on the in-process server's
/// world tick (<see cref="Hooks"/>).
/// </summary>
internal sealed class VesperLink : IDisposable
{
    /// <summary>The in-process server's world tick (single player). Its body is a <c>using</c> (try/finally), which
    /// the .NET 9 JIT never inlines, so the postfix cannot be bypassed by inlining. Internal, in SpaceEngineers2.dll:
    /// assembly-qualified so the lookup also loads that assembly where it is not loaded yet (the skill's compat-check).</summary>
    public const string TickType = "Keen.Game2.InProcessServerWorldTickComponent, SpaceEngineers2";
    public const string TickMethod = "TickServerInternal";
    /// <summary>Consecutive failing ticks before the link turns itself off.</summary>
    private const int MaxConsecutiveFailures = 20;
    /// <summary>How long the plugin's Dispose waits for her to stop (the game is closing).</summary>
    private static readonly TimeSpan CompanionStopWait = TimeSpan.FromSeconds(5);

    internal static VesperLink? Instance;
    /// <summary>Binding diagnostics (filled while the features are checked), reported by <c>link.status</c>.</summary>
    internal static readonly Dictionary<string, string> Diag = [];

    private readonly LinkLog _log = new();
    private readonly LinkHost _host;
    private readonly PipeServer _pipe;
    private readonly GameApi _game;
    // GameCompanion and InProcessLink, held loosely typed so this class loads even without her DLLs
    private object? _companion;
    private IDisposable? _companionLink;
    private int _failures;
    private bool _broken;

    public LinkHost Host => _host;

    private VesperLink(string version)
    {
        string dir = RuntimeDir.Path;
        Directory.CreateDirectory(dir);
        _log.Info($"Vesper Link {version} starting (game {GameVersion()}), files in {dir}");
        _game = new GameApi(_log, Diag);
        _host = new LinkHost(version, _log.Info, RuntimeDir.File("status.json"));
        _pipe = new PipeServer(Protocol.PipeName, _host.Handle, _log.Info);
    }

    /// <summary>Starts the link when the "Vesper Link" feature is on. Never throws.</summary>
    public static void Start(string version)
    {
        if (!Hooks.Link.On)
        {
            Log.Write($"Vesper Link stays off: {Hooks.Link.OffReason}");
            return;
        }
        try
        {
            var link = new VesperLink(version);
            link._game.BindTickComponent(AccessTools.TypeByName(TickType)!);
            HoloRender.Attach(link._host.Holo, link._log);
            VesperHud.Attach(link._host.Hud, link._log);
            if (!Hooks.Holo.On)
                link._host.Holo.ReportRenderBinding($"off: {Hooks.Holo.OffReason}");
            if (!Hooks.Hud.On)
                link._host.Hud.ReportRender($"off: {Hooks.Hud.OffReason}");
            GameChatLine.Available = Hooks.ChatLine.On;
            foreach (var f in Feature.All)
                Diag[$"feature {f.Name}"] = f.On ? "on" : $"off: {f.OffReason}";
            Instance = link;
            // The game never disposes its plugins on exit: without this she would leave her page, pid and Vesper.url
            // files behind (and her Claude Code session unended) every time the game closes. The engine's Dispose
            // ("Clean stop at exit") is the real one; ProcessExit only catches an exit that skips it.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => StopAtExit();
            link._pipe.Start();
            link._log.Info($"listening on \\\\.\\pipe\\{Protocol.PipeName}");
            foreach (var (k, v) in link._game.Diagnostics)
                link._log.Info($"binding {k}: {v}");
            try
            {
                link.StartCompanion(version);
            }
            catch (Exception e)
            {
                // her DLLs missing or broken: the link stays up without her
                link._log.Error($"the companion is off this session: {e.GetType().Name}: {e.Message}");
            }
        }
        catch (Exception e)
        {
            Instance = null;
            Log.Write($"Vesper Link failed to start, it is off for this session: {e}");
        }
    }

    private static string GameVersion()
    {
        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SpaceEngineers2");
            return asm?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? asm?.GetName().Version?.ToString() ?? "?";
        }
        catch
        {
            return "?";
        }
    }

    /// <summary>Harmony postfix ("Vesper Link" feature): runs on the server thread after each world tick.</summary>
    private static void TickPostfix(object __instance)
    {
        var e = Instance;
        if (e is null || e._broken)
            return;
        try
        {
            if (e._game.BeginTick(__instance))
                e._host.OnWorldUnloaded(); // a different session than last tick: the old world's missions are void
            e._host.Tick(e._game);
            e._failures = 0;
        }
        catch (Exception ex)
        {
            e._failures++;
            e._log.Error($"tick failed ({e._failures}/{MaxConsecutiveFailures}): {ex}");
            if (e._failures >= MaxConsecutiveFailures)
            {
                e._broken = true;
                e._log.Error("too many failing ticks: Vesper Link switches itself off for this session");
                try
                {
                    e._game.ReleaseAll();
                }
                catch (Exception ex2)
                {
                    e._log.Error($"release: {ex2.Message}");
                }
            }
        }
        finally
        {
            e._game.EndTick();
        }
    }

    /// <summary>Vesper herself, in process. Returns at once: she comes up on the thread pool. Its own method, so a
    /// missing DLL of hers fails this call and not the link's start.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void StartCompanion(string version)
    {
        var link = new InProcessLink(_host.Handle, _log.Error);
        _companionLink = link;
        _companion = GameCompanion.Start(new GameCompanion.Options
        {
            Link = link,
            PluginDir = Path.GetDirectoryName(typeof(VesperLink).Assembly.Location) ?? "",
            RuntimeDir = RuntimeDir.Path,
            Log = _log.Info,
            Version = version,
        });
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void StopCompanion(TimeSpan wait) => (_companion as GameCompanion)?.Stop(wait);

    /// <summary>Stops the link and her (the plugin's Dispose). Once; later calls do nothing.</summary>
    public static void Stop() => Interlocked.Exchange(ref Instance, null)?.Dispose();

    /// <summary>The process is exiting (the game closed without disposing its plugins): stop her with a short wait, so
    /// the game's exit is not held up long, and flush the log.</summary>
    private static void StopAtExit()
    {
        try
        {
            if (Interlocked.Exchange(ref Instance, null) is { } e)
            {
                e._log.Info("the game is exiting: stopping");
                e.Dispose(ExitStopWait);
            }
        }
        catch (Exception)
        {
            // the process is ending anyway
        }
        Log.Flush();
    }

    /// <summary>Harmony prefix ("Clean stop at exit"): the engine is shutting down (main thread, the game closing).</summary>
    private static void BeforeEngineDispose(bool disposing)
    {
        if (disposing)
            StopAtExit();
    }

    /// <summary>How long she gets to stop when the process exits.</summary>
    private static readonly TimeSpan ExitStopWait = TimeSpan.FromSeconds(2);

    public void Dispose() => Dispose(CompanionStopWait);

    private void Dispose(TimeSpan companionWait)
    {
        // she goes first: her last HUD update still needs the link
        if (_companion is not null)
        {
            try
            {
                StopCompanion(companionWait);
            }
            catch (Exception e)
            {
                _log.Error($"stopping the companion: {e.Message}");
            }
        }
        _companionLink?.Dispose();
        _pipe.Dispose();
        _host.Dispose();
        _log.Info("Vesper Link stopped");
    }
}

/// <summary>The link's log lines, into the plugin log (SE2Core's <see cref="Log"/>: one file per game process in
/// %APPDATA%\SpaceEngineers2\Vesper). Safe from any thread, never throws.</summary>
internal sealed class LinkLog
{
    public void Info(string message) => Log.Write(message);
    public void Warn(string message) => Log.Write("warning: " + message);
    public void Error(string message) => Log.Write("error: " + message);
}
