using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Vesper.Companion;
using Vesper.Companion.Hosting;
using Vesper.Core;
using Vesper.Companion.Link;
using Vesper.Companion.Speech;
using Vesper.Voice;

namespace SE2Vesper.Hosting;

/// <summary>
/// Vesper herself inside the game: the companion (voice, push-to-talk, her chat, background jobs, the HUD's content)
/// and her settings page, run in the plugin's process once Vesper Link is up. She talks to the link in process
/// (<see cref="InProcessLink"/>); the vesper CLI still uses the pipe.
/// <list type="bullet">
/// <item>Start returns at once: everything (her settings, her thread, the page) comes up on the thread pool. Stop
/// waits a bounded time, then leaves the rest to the game's exit (her child processes are in a job object that
/// ends them with the game).</item>
/// <item>Any failure is logged ("the companion is off this session: why") and leaves Vesper Link working.</item>
/// <item>She stays off when another companion runs (<c>companion.pid</c> in her data dir is alive:
/// <c>vesper companion run</c> or an older version's), when the <c>no-companion</c> switch is in the runtime folder,
/// or when <c>in_game</c> is false in <c>companion.json</c>.</item>
/// </list>
/// No game types here (the plugin's boundary): the game side hands in the link and the folders.
/// </summary>
public sealed class GameCompanion
{
    /// <summary>A file of this name in the runtime folder keeps her off in game.</summary>
    public const string NoCompanionSwitch = "no-companion";

    public sealed class Options
    {
        public required ILink Link { get; init; }

        /// <summary>The plugin's folder (her DLLs; a release keeps vesper.exe and the jobs' workspace beside them).</summary>
        public required string PluginDir { get; init; }

        /// <summary>The plugin's runtime folder (switches, logs; her page's Vesper.url shortcut goes here).</summary>
        public required string RuntimeDir { get; init; }

        /// <summary>The plugin log (any thread).</summary>
        public required Action<string> Log { get; init; }

        /// <summary>Her data dir (default <c>~/.se2-vesper</c> or <c>SE2_VESPER_HOME</c>).</summary>
        public string? DataDir { get; init; }

        public string Version { get; init; } = "";

        /// <summary>Her speech parts (default Vesper.Voice's; text only when they cannot load).</summary>
        public Func<IVoiceFactory?>? Voice { get; init; }

        public bool UseKeys { get; init; } = true;

        /// <summary>Tests: no real credential store, browser, Claude Code check or fixed port.</summary>
        public ICredentialStore? Credentials { get; init; }
        public Action<string>? OpenUrl { get; init; }
        public Func<string, CancellationToken, Task<bool?>>? ClaudeSignedIn { get; init; }
        public Func<string, string?>? FindClaude { get; init; }
        public int? PagePort { get; init; }
    }

    private readonly Options _o;
    private Task _starting = Task.CompletedTask;
    private volatile CompanionHost? _host;

    private GameCompanion(Options options) => _o = options;

    /// <summary>The host while she is up (or was: it keeps her page and state), else null.</summary>
    public CompanionHost? Host => _host;

    /// <summary>The start in progress (tests wait on it).</summary>
    public Task Starting => _starting;

    /// <summary>Starts her in the background and returns at once. Never throws.</summary>
    public static GameCompanion Start(Options options)
    {
        var g = new GameCompanion(options);
        g._starting = Task.Run(g.StartAsync).Observe();
        return g;
    }

    private async Task StartAsync()
    {
        try
        {
            if (File.Exists(Path.Combine(_o.RuntimeDir, NoCompanionSwitch)))
            {
                Log($"the companion stays off: the {NoCompanionSwitch} switch is in {_o.RuntimeDir}");
                return;
            }
            var paths = new CompanionPaths(_o.DataDir ?? CompanionPaths.DefaultDataDir());
            if (!InGame(paths))
            {
                Log($"the companion stays off in game: in_game is false in {paths.ConfigFile} (`vesper companion run` runs her instead)");
                return;
            }
            var host = new CompanionHost(new CompanionHostOptions
            {
                Link = _o.Link,
                DataDir = paths.DataDir,
                AppDir = _o.PluginDir,
                Voice = MakeVoice(),
                UseKeys = _o.UseKeys,
                Credentials = _o.Credentials,
                Log = _o.Log,
                ShortcutDir = _o.RuntimeDir,
                OpenUrl = _o.OpenUrl,
                ClaudeSignedIn = _o.ClaudeSignedIn,
                FindClaude = _o.FindClaude,
                PagePort = _o.PagePort,
                Version = _o.Version,
                // typing goes through the game's input (a keyboard hook from in here never gets a key), and her keys
                // count while the game is in front, as the game's own do
                ChatLine = (onEvent, closeVk) => new GameChatLine(onEvent, closeVk),
                KeysActive = Vesper.Companion.Input.KeyWatcher.ThisProcessInFront,
            });
            _host = host;
            await host.StartAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"the companion is off this session: {e}");
        }
    }

    private bool InGame(CompanionPaths paths)
    {
        try
        {
            return Config.Load(paths.ConfigFile).InGame;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return true; // the host reports the broken file and runs her on her defaults
        }
    }

    private IVoiceFactory? MakeVoice()
    {
        if (_o.Voice is not null)
            return _o.Voice();
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            return WindowsVoice();
        }
        catch (Exception e)
        {
            Log($"the companion is text only: her voice did not load ({e.GetType().Name}: {e.Message})");
            return null;
        }
    }

    // Its own method: if Vesper.Voice.dll (or NAudio) is missing, this call fails, not StartAsync.
    [MethodImpl(MethodImplOptions.NoInlining)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private VoiceFactory WindowsVoice() => new(line =>
    {
        if (_host?.Current is { } her)
            her.Note(line);
        else
            Log($"companion voice: {line}");
    });

    /// <summary>Stops her and her page, waiting at most <paramref name="wait"/> (the plugin's Dispose). Never throws.</summary>
    public void Stop(TimeSpan wait)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            if (!_starting.Wait(wait))
                Log("the companion was still starting at shutdown");
            if (_host is not { } host)
                return;
            var left = wait - sw.Elapsed;
            if (left < TimeSpan.FromMilliseconds(500))
                left = TimeSpan.FromMilliseconds(500);
            // Both waits are bounded; what runs on past them is observed, so its end, whatever it is, never comes
            // back as an unobserved task exception (fatal in the game).
            var stop = host.StopAsync(left * 0.8).Observe(e => Log($"stopping the companion: {e.Message}"));
            if (!stop.Wait(left))
                Log($"the companion did not stop within {wait.TotalSeconds:0} s: what is left ends with the game");
            var leftovers = host.Leftovers();
            Log(leftovers.Count == 0 ? "the companion stopped" : $"the companion stopped; still winding down: {string.Join(", ", leftovers)}");
            host.DisposeAsync().AsTask().Observe(e => Log($"stopping the companion: {e.Message}")).Wait(TimeSpan.FromSeconds(1));
        }
        catch (Exception e)
        {
            Log($"stopping the companion: {e.Message}");
        }
    }

    private void Log(string line)
    {
        try
        {
            _o.Log(line);
        }
        catch (Exception)
        {
            // the plugin log is best effort
        }
    }

    /// <summary>Loads every assembly she needs from the plugin's folder, and the native speech libraries, without
    /// starting anything (the offline load check). Returns what was loaded from where; throws what failed.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string CheckDependencies()
    {
        var types = new[]
        {
            typeof(CompanionHost), typeof(VoiceFactory), typeof(Vesper.Core.Json.PyJson), typeof(NAudio.Wave.WaveFormat),
            typeof(NAudio.CoreAudioApi.MMDeviceEnumerator), typeof(System.Numerics.Tensors.TensorPrimitives),
        };
        var lines = types.Select(t => t.Assembly).Distinct()
            .Select(a => $"{a.GetName().Name} {a.GetName().Version} ({a.Location})").ToList();
        if (OperatingSystem.IsWindows())
            lines.Add(VoiceDiagnostics.Describe()); // sherpa-onnx's managed and native parts, onnxruntime
        return string.Join("\n", lines);
    }
}
