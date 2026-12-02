using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vesper.Companion.Brains;
using Vesper.Companion.Jobs;
using Vesper.Companion.Link;
using Vesper.Companion.Processes;
using Vesper.Companion.Settings;
using Vesper.Companion.Speech;

namespace Vesper.Companion.Hosting;

/// <summary>What a host gives <see cref="CompanionHost"/>.</summary>
public sealed class CompanionHostOptions
{
    /// <summary>How she reaches Vesper Link (in the game: an in-process call into the plugin).</summary>
    public required ILink Link { get; init; }

    /// <summary>Her settings, log, jobs and the page's files (<c>~/.se2-vesper</c> or <c>SE2_VESPER_HOME</c>).</summary>
    public string DataDir { get; init; } = CompanionPaths.DefaultDataDir();

    /// <summary>The folder of the DLLs that run her (the plugin's): her jobs look for their workspace and vesper.exe
    /// from here (<see cref="JobSetup"/>).</summary>
    public string? AppDir { get; init; }

    /// <summary>Microphone, speech to text and her voice; null: text only.</summary>
    public IVoiceFactory? Voice { get; init; }

    public bool UseVoice { get; init; } = true;
    public bool UseMicrophone { get; init; } = true;

    /// <summary>The push-to-talk, HUD and chat keys.</summary>
    public bool UseKeys { get; init; } = true;

    /// <summary>Where endpoint keys are kept (default: the Windows Credential Manager).</summary>
    public ICredentialStore? Credentials { get; init; }

    /// <summary>The host's own log (the plugin's log in the game): what the host does, and her system, job and error
    /// lines. Any thread; keep it quick.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Serve the settings page.</summary>
    public bool ServePage { get; init; } = true;

    /// <summary>A port for the page instead of the settings' <c>page_port</c> (tests: 0, any free one).</summary>
    public int? PagePort { get; init; }

    /// <summary>Where the page's <c>Vesper.url</c> shortcut goes (the plugin's runtime folder), or null.</summary>
    public string? ShortcutDir { get; init; }

    /// <summary>Opens a URL in the default browser (tests stand in).</summary>
    public Action<string>? OpenUrl { get; init; }

    /// <summary>Whether Claude Code (its path given) is signed in; null when it cannot tell. Default:
    /// <c>claude auth status</c>.</summary>
    public Func<string, CancellationToken, Task<bool?>>? ClaudeSignedIn { get; init; }

    /// <summary>Finds Claude Code (tests stand in; default <see cref="BrainFactory.FindClaude"/>).</summary>
    public Func<string, string?>? FindClaude { get; init; }

    /// <summary>Makes the HTTP stack of the page's endpoint test (tests answer there; default a real one).</summary>
    public Func<HttpMessageHandler>? EndpointHandler { get; init; }

    /// <summary>Where her jobs run and how they call the CLI, from her settings (default:
    /// <see cref="JobSetup.Resolve"/> from <see cref="AppDir"/>).</summary>
    public Func<Config, JobCli>? Jobs { get; init; }

    /// <summary>Shown on the page.</summary>
    public string Version { get; init; } = "";

    /// <summary>Makes her chat line (<see cref="CompanionOptions.ChatLine"/>; the game: the game's own input).</summary>
    public Func<Action<string, string>, int?, Input.ITypingLine>? ChatLine { get; init; }

    /// <summary>Whether her keys count now (<see cref="CompanionOptions.KeysActive"/>; the game: its window in front).</summary>
    public Func<bool>? KeysActive { get; init; }

    /// <summary>Tests: her chat backend.</summary>
    internal Func<Config, IBrain>? Brain { get; init; }
}

/// <summary>
/// Runs Vesper for a host that is not a terminal (the game plugin): starts her unless another companion runs, keeps
/// her settings page up (which outlives her: it is how the player fixes a setting she cannot start without, then
/// restarts her), restarts her when asked, and stops everything with a bounded wait. Nothing here throws into the
/// host and nothing blocks the caller longer than a file read: she runs on her own thread, the page on the thread
/// pool. Her conversation is kept for the page (<see cref="Feed"/>).
/// </summary>
public sealed class CompanionHost : IAsyncDisposable
{
    public const string Off = "off", Starting = "starting", Running = "running", Stopped = "stopped";

    /// <summary>Settings she reads only when she starts (a change needs a restart of her). The live ones change at
    /// once; page_port and in_game need a new game.</summary>
    internal static readonly string[] RestartKeys =
    [
        "mode", "claude_model", "claude_effort", "api_base", "api_model", "api_key_env", "api_params", "history",
        "stt_model", "stt_path", "mic", "voice", "voice_pitch", "ptt", "hud", "read", "skip", "chat", "agent",
        "agent_model", "agent_effort", "agent_builtin_tools", "agent_tools", "max_jobs", "job_timeout_s",
        "jobs_workspace", "vesper_cli",
    ];

    readonly CompanionHostOptions _o;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly ChildProcesses _children = new();
    readonly object _cacheGate = new();
    volatile Companion? _her;
    Companion? _retired;
    Config? _startedWith;
    SettingsServer? _page;
    volatile string _state = Stopped;
    volatile string _why = "";
    volatile bool _keyChanged;
    volatile string? _envKeyBase;
    (double At, string? Path, bool? SignedIn, Task? Checking) _claude = (-1, null, null, null);
    (double At, JsonObject Status) _link = (-1, []);
    int _disposed;

    public CompanionHost(CompanionHostOptions options)
    {
        _o = options;
        Paths = new CompanionPaths(options.DataDir);
    }

    public CompanionPaths Paths { get; }

    /// <summary><see cref="Off"/> (another companion runs), <see cref="Starting"/>, <see cref="Running"/> or
    /// <see cref="Stopped"/>.</summary>
    public string State => _state;

    /// <summary>Why she is off or stopped ("" while she runs).</summary>
    public string Why => _why;

    /// <summary>The settings page (its secret token in the path), or null.</summary>
    public string? PageUrl => _page?.Url;

    /// <summary>She, while she runs.</summary>
    public Companion? Current => _her;

    internal ConversationFeed Feed { get; } = new();
    internal CompanionHostOptions Options => _o;
    internal ICredentialStore Credentials => _o.Credentials ?? WindowsCredentialStore.Default;

    /// <summary>The endpoint a key in the environment (VESPER_API_KEY) is for: the api_base in her settings when this
    /// host first read them. It stays that one for the session, so neither a restart with another api_base nor the
    /// page's endpoint test sends it to a different host (<see cref="Config.ApiKey"/>).</summary>
    internal string EnvKeyBase => _envKeyBase ??= LoadConfig().ApiBase;

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Starts her and her settings page, unless another companion runs (then nothing here starts and
    /// <see cref="Why"/> says why). Never throws: a failure leaves her <see cref="Stopped"/> with the reason.</summary>
    public async Task StartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed != 0 || _state is Running or Starting) return;
            Directory.CreateDirectory(Paths.DataDir);
            if (CompanionInstance.Running(Paths.PidFile) is { } other)
            {
                SetOff($"another Vesper is running (pid {other}, `vesper companion run` or the launcher's): she stays off here");
                return;
            }
            var cfg = LoadConfig();
            _envKeyBase ??= cfg.ApiBase;
            Feed.Preload(Paths.LogFile);
            if (_o.ServePage) StartPage(cfg);
            StartHer(cfg);
        }
        catch (Exception e)
        {
            SetStopped($"{ErrorNames.Of(e)}: {e.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops her and starts her again with the settings as they are now (the page's "Restart Vesper").</summary>
    public async Task RestartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed != 0 || _state == Off) return;
            _state = Starting;
            await StopHerAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (CompanionInstance.Running(Paths.PidFile) is { } other)
            {
                SetOff($"another Vesper is running (pid {other}): she stays off here");
                return;
            }
            var cfg = LoadConfig();
            if (_o.ServePage && _page is null) StartPage(cfg);
            _keyChanged = false;
            StartHer(cfg);
        }
        catch (Exception e)
        {
            SetStopped($"{ErrorNames.Of(e)}: {e.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops her (waiting up to <paramref name="grace"/> for her to wind down; whatever she started ends
    /// either way) and the settings page.</summary>
    public async Task StopAsync(TimeSpan? grace = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopHerAsync(grace ?? TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await StopPageAsync().ConfigureAwait(false);
            if (_state != Off) _state = Stopped;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        _children.Dispose();
    }

    /// <summary>What is still running after a stop (her thread winding down, the page), for the host's log;
    /// empty when everything ended.</summary>
    public IReadOnlyList<string> Leftovers()
    {
        var o = new List<string>();
        if (_her is not null) o.Add("Vesper herself (not stopped)");
        if (_retired is { LoopAlive: true }) o.Add("her thread (still winding down)");
        if (_page is not null) o.Add("the settings page");
        return o;
    }

    void StartHer(Config cfg)
    {
        var jobs = (_o.Jobs ?? (c => JobSetup.Resolve(c, _o.AppDir)))(cfg);
        var her = new Companion(new CompanionOptions
        {
            Config = cfg, Link = _o.Link, Voice = _o.Voice, UseVoice = _o.UseVoice, UseMicrophone = _o.UseMicrophone,
            UseKeys = _o.UseKeys, DataDir = Paths.DataDir, Jobs = jobs, Credentials = Credentials,
            ClaimInstance = true, KeepRunningWithoutBrain = true, OpenSettings = OpenPage, Log = OnLine,
            Brain = _o.Brain?.Invoke(cfg), EnvKeyBase = EnvKeyBase, ChatLine = _o.ChatLine, KeysActive = _o.KeysActive,
        });
        _state = Starting;
        try
        {
            her.Start();
        }
        catch (AlreadyRunningException e)
        {
            her.Dispose();
            SetOff($"{e.Message}: she stays off here");
            StopPageAsync().Forget(x => Log($"stopping the settings page: {x.Message}"));
            return;
        }
        _startedWith = cfg.Clone();
        _her = her;
        _why = "";
        _state = Running;
        Log($"Vesper is up (her files: {Paths.DataDir}){(jobs.Unavailable is { } why ? $"; background jobs are unavailable: {why}" : "")}");
        WatchAsync(her).Forget(x => Log($"watching Vesper: {x.Message}"));
    }

    async Task WatchAsync(Companion her)
    {
        string why;
        try
        {
            await her.Completion.ConfigureAwait(false);
            why = "she stopped";
        }
        catch (Exception e)
        {
            why = e.Message;
        }
        if (!ReferenceEquals(_her, her)) return; // stopped on purpose
        _her = null;
        _retired = her;
        SetStopped(why);
    }

    async Task StopHerAsync(TimeSpan grace)
    {
        var her = _her;
        _her = null;
        if (her is null) return;
        _retired = her;
        try
        {
            await her.StopAsync(grace).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"stopping Vesper: {e.Message}");
        }
    }

    void SetOff(string why)
    {
        _state = Off;
        _why = why;
        Log($"the companion stays off: {why}");
    }

    void SetStopped(string why)
    {
        _state = Stopped;
        _why = why;
        // Never the page's URL: its token is the page's only lock, and logs get shared.
        Log($"the companion is off this session: {why}"
            + (_page is not null ? " (the settings page can fix her settings and restart her: /settings, or Vesper.url in the plugin's folder)" : ""));
    }

    Config LoadConfig()
    {
        try
        {
            return Config.Load(Paths.ConfigFile);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Log($"companion.json could not be read ({e.Message}): her defaults this time");
            return new Config();
        }
    }

    void Log(string line)
    {
        try
        {
            _o.Log?.Invoke(line);
        }
        catch (Exception)
        {
            // the host's log failing is not hers to fix
        }
    }

    /// <summary>Her log sink (her thread): the page's feed, and the host's log for what is not conversation.</summary>
    void OnLine(string who, string text)
    {
        Feed.Add(who, text);
        if (who is "system" or "error" or "job") Log($"companion {who}: {Py.Head(text, 400)}");
    }

    // ------------------------------------------------------------------ the settings page

    void StartPage(Config cfg)
    {
        if (_page is not null) return;
        try
        {
            var port = _o.PagePort ?? (cfg.PagePort is > 0 and <= 65535 ? cfg.PagePort : Config.DefaultPagePort);
            _page = SettingsServer.Start(this, port);
            SettingsPageInfo.Write(Paths, _page.Url, _o.ShortcutDir);
            // The port only: the URL's token is the page's only lock, and logs get shared.
            Log($"settings page on 127.0.0.1:{_page.Port} ({_page.Transport}); open it with /settings or Vesper.url");
        }
        catch (Exception e)
        {
            Log($"the settings page did not start: {e.Message}");
        }
    }

    async Task StopPageAsync()
    {
        var page = _page;
        _page = null;
        if (page is null) return;
        try
        {
            SettingsPageInfo.Remove(Paths, page.Url, _o.ShortcutDir);
            await page.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"stopping the settings page: {e.Message}");
        }
    }

    /// <summary>Opens the settings page in the default browser; false when there is none.</summary>
    public bool OpenPage()
    {
        if (_page?.Url is not { } url) return false;
        (_o.OpenUrl ?? ShellOpen)(url);
        return true;
    }

    static void ShellOpen(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();

    // ------------------------------------------------------------------ what the page shows

    /// <summary>Settings that changed in companion.json since she started and wait for a restart of her.</summary>
    internal List<string> RestartNeeded(Config onDisk)
    {
        if (_her is null || _startedWith is not { } was) return [];
        var a = was.ToJson();
        var b = onDisk.ToJson();
        var o = RestartKeys.Where(k => PyJson.Dumps(a[k]) != PyJson.Dumps(b[k])).ToList();
        if (_keyChanged) o.Add("api_key");
        return o;
    }

    internal void KeyChanged() => _keyChanged = true;

    internal Config ConfigOnDisk() => LoadConfig();

    /// <summary>Claude Code: where it is and whether it is signed in (checked in the background, at most once a
    /// minute unless <paramref name="refresh"/>).</summary>
    internal async Task<JsonObject> ClaudeAsync(string agent, bool refresh, CancellationToken ct)
    {
        Task? checking;
        lock (_cacheGate)
        {
            var stale = Py.Now() - _claude.At > 60;
            if ((refresh || stale) && _claude.Checking is null)
                _claude.Checking = CheckClaudeAsync(agent).Observe();
            checking = _claude.Checking;
        }
        if (refresh && checking is not null)
        {
            try
            {
                await checking.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException)
            {
            }
        }
        lock (_cacheGate)
        {
            return new JsonObject
            {
                ["path"] = _claude.Path, ["signed_in"] = _claude.SignedIn, ["checking"] = _claude.Checking is not null,
            };
        }
    }

    async Task CheckClaudeAsync(string agent)
    {
        await Task.Yield();
        string? path = null;
        bool? signedIn = null;
        try
        {
            path = (_o.FindClaude ?? BrainFactory.FindClaude)(agent);
            if (path is not null) signedIn = await (_o.ClaudeSignedIn ?? AuthStatusAsync)(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // unknown
        }
        lock (_cacheGate) _claude = (Py.Now(), path, signedIn, null);
    }

    /// <summary><c>claude auth status</c> (JSON with <c>loggedIn</c>), as setup.ps1 asked it.</summary>
    async Task<bool?> AuthStatusAsync(string exe, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        psi.ArgumentList.Add("auth");
        psi.ArgumentList.Add("status");
        psi.Environment.Remove("CLAUDECODE");
        using var p = _children.Start(psi);
        p.StandardInput.Close();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = p.StandardError.ReadToEndAsync(cts.Token); // like DEVNULL: never let it fill up
        try
        {
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var text = await stdout.ConfigureAwait(false);
            return JsonNode.Parse(text) is JsonObject o && o["loggedIn"] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        }
        catch (Exception e) when (e is OperationCanceledException or JsonException or IOException)
        {
            return null;
        }
        finally
        {
            // both reads end (or are observed) before the process is disposed: a read faulting under a disposed
            // stream, with nobody looking, would end the game
            cts.Cancel();
            await ChildProcesses.KillTreeAsync(p, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await Background.SettleAsync(TimeSpan.FromSeconds(2), stdout, stderr).ConfigureAwait(false);
        }
    }

    /// <summary>The game as Vesper Link reports it (<c>link.status</c>, kept 2 s).</summary>
    internal async Task<JsonObject> LinkAsync(CancellationToken ct)
    {
        lock (_cacheGate)
        {
            if (Py.Now() - _link.At < 2) return (JsonObject)_link.Status.DeepClone();
        }
        JsonObject o;
        try
        {
            var s = await _o.Link.CallAsync("link.status", null, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            o = new JsonObject
            {
                ["connected"] = true, ["version"] = s.Get("version")?.DeepClone(),
                ["world_loaded"] = Py.Truthy(s.Get("world_loaded")), ["world"] = s.Get("world")?.DeepClone(),
                ["simulating"] = Py.Truthy(s.Get("simulating")), ["error"] = "",
            };
        }
        catch (Exception e) when (e is LinkException or TimeoutException or OperationCanceledException)
        {
            o = new JsonObject { ["connected"] = false, ["error"] = e.Message };
        }
        lock (_cacheGate) _link = (Py.Now(), o);
        return (JsonObject)o.DeepClone();
    }
}
