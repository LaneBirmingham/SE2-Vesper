using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SE2Launcher.Core;
using SE2Launcher.Core.Plugins;

namespace SE2Launcher;

public sealed record NoteVm(Level Level, string Text);

public sealed class ActionVm(PluginAction action, MainViewModel main, PluginVm owner) : Observable
{
    public string Label => action.Label;

    public bool Primary => action.Primary;

    public Command Run { get; } = new(
        () => main.RunAction(owner, action),
        () => !main.Busy && !(action.NeedsGameClosed && main.GameRunning));

    public string Key => $"{action.Id}|{action.Label}|{action.Primary}";
}

public sealed class PluginVm : Observable
{
    private readonly MainViewModel _main;
    private bool _on;
    private bool _loadable;
    private string? _version;
    private NoteVm? _live;
    private Level _level;
    private string _actionsKey = "";

    public PluginVm(ILaunchPlugin plugin, string glyph, bool on, MainViewModel main)
    {
        Plugin = plugin;
        Glyph = glyph;
        _on = on;
        _main = main;
    }

    public ILaunchPlugin Plugin { get; }

    public string Name => Plugin.Name;

    public string Description => Plugin.Description;

    public string Glyph { get; }

    public PluginReport? Report { get; private set; }

    /// <summary>The person's choice; it only takes effect while the plugin can load.</summary>
    public bool IsOn
    {
        get => _on && _loadable;
        set
        {
            if (!_loadable || _on == value)
                return;
            _on = value;
            Raise();
            _main.SelectionChanged(this, value);
        }
    }

    /// <summary>The switch position the person chose, whether or not the plugin can load right now.</summary>
    public bool Chosen => _on;

    public bool Loadable
    {
        get => _loadable;
        private set
        {
            if (Set(ref _loadable, value))
                Raise(nameof(IsOn));
        }
    }

    public string? Version { get => _version; private set => Set(ref _version, value); }

    public Level Level { get => _level; private set => Set(ref _level, value); }

    public ObservableCollection<NoteVm> Notes { get; } = [];

    public NoteVm? Live { get => _live; private set => Set(ref _live, value); }

    public ObservableCollection<ActionVm> Actions { get; } = [];

    public void Apply(PluginReport r)
    {
        Report = r;
        Loadable = r.Loadable;
        Version = r.Version is { } v ? "v" + v : null;
        Level = r.Notes.Count == 0 ? Level.Ok : r.Notes.Max(n => n.Level);
        Sync(Notes, r.Notes.Select(n => new NoteVm(n.Level, n.Text)).ToList());
        Live = r.Live is { } l ? new NoteVm(l.Level, l.Text) : null;
        string key = string.Join(",", r.Actions.Select(a => $"{a.Id}|{a.Label}|{a.Primary}"));
        if (key != _actionsKey)
        {
            _actionsKey = key;
            Actions.Clear();
            foreach (var a in r.Actions)
                Actions.Add(new ActionVm(a, _main, this));
        }
    }

    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        if (target.SequenceEqual(items))
            return;
        target.Clear();
        foreach (var i in items)
            target.Add(i);
    }
}

public sealed record Snapshot(Steam? Steam, GameInstall? Game, string? GameProblem, GameState State, IReadOnlyDictionary<string, PluginReport> Reports, string? SteamLaunchOptions);

public sealed class MainViewModel : Observable
{
    private readonly IMachine _machine;
    private readonly string _settingsPath;
    private readonly LauncherSettings _settings;
    private readonly string? _repoRoot;
    private Steam? _steam;
    private GameInstall? _game;
    private string? _gameProblem;
    private GameState _state = GameState.Closed;
    private bool _busy;
    private string _gameStatus = "Looking for the game";
    private Level _gameLevel = Level.Info;
    private string _subtitle = "";
    private string _launchDetail = "";
    private string _commandLine = "";
    private bool _refreshing;
    private DateTimeOffset _launchedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _discoveredAt = DateTimeOffset.MinValue;
    private string? _launchOptions;
    private DispatcherTimer? _timer;

    public MainViewModel(IMachine machine, string? repoRoot, string? settingsPath = null)
    {
        _machine = machine;
        _repoRoot = repoRoot;
        _settingsPath = settingsPath ?? LauncherSettings.DefaultPath(machine);
        _settings = LauncherSettings.Load(_settingsPath);
        Plugins =
        [
            new PluginVm(new VesperLinkPlugin(), "\uE99A", _settings.IsOn("vesper-link"), this),
            new PluginVm(new VBindPlugin(), "\uE7FC", _settings.IsOn("vbind"), this),
        ];
        Launch = new Command(() => _ = LaunchAsync(), () => CanLaunch);
        Refresh = new Command(() => _ = RefreshAsync(force: true), () => !Busy);
        OpenGameFolder = new Command(() => Open(_game?.Root), () => _game is not null);
        ClearLog = new Command(() => Log.Clear());
    }

    public ObservableCollection<PluginVm> Plugins { get; }

    public ObservableCollection<string> Log { get; } = [];

    public ObservableCollection<NoteVm> LaunchNotes { get; } = [];

    public Command Launch { get; }

    public Command Refresh { get; }

    public Command OpenGameFolder { get; }

    public Command ClearLog { get; }

    public string Version { get; } = "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0");

    public bool Busy
    {
        get => _busy;
        private set
        {
            if (Set(ref _busy, value))
            {
                Raise(nameof(CanLaunch));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool GameRunning => _state.Running;

    public string GameStatus { get => _gameStatus; private set => Set(ref _gameStatus, value); }

    public Level GameLevel { get => _gameLevel; private set => Set(ref _gameLevel, value); }

    public string Subtitle { get => _subtitle; private set => Set(ref _subtitle, value); }

    public string LaunchDetail { get => _launchDetail; private set => Set(ref _launchDetail, value); }

    public string CommandLine { get => _commandLine; private set => Set(ref _commandLine, value); }

    public string LaunchLabel => GameRunning ? "Running" : Busy ? "Starting" : "Launch";

    public bool CanLaunch => !Busy && Plan() is { CanLaunch: true } && _machine.Now - _launchedAt > TimeSpan.FromSeconds(20);

    private LauncherContext? Context => _game is null ? null : new LauncherContext(_machine, _game, _repoRoot);

    public void Start()
    {
        _ = RefreshAsync(force: true);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => _ = RefreshAsync(force: false);
        _timer.Start();
    }

    /// <summary>Gathers everything off the UI thread; game discovery and Steam's config only now and then.</summary>
    public async Task RefreshAsync(bool force)
    {
        if (_refreshing)
            return;
        _refreshing = true;
        try
        {
            var selected = Plugins.ToDictionary(p => p.Plugin.Id, p => p.Chosen);
            bool rediscover = force || _game is null && _machine.Now - _discoveredAt > TimeSpan.FromSeconds(10);
            var snap = await Task.Run(() =>
            {
                if (rediscover)
                {
                    _discoveredAt = _machine.Now;
                    _steam = Steam.Find(_machine);
                    _game = GameInstall.Find(_machine, _steam, out _gameProblem);
                    _launchOptions = _steam?.LaunchOptions(Steam.Se2AppId);
                }
                var state = GameState.Read(_machine);
                var reports = new Dictionary<string, PluginReport>();
                if (_game is not null)
                {
                    var ctx = new LauncherContext(_machine, _game, _repoRoot);
                    foreach (var p in Plugins)
                    {
                        try
                        {
                            reports[p.Plugin.Id] = p.Plugin.Inspect(ctx, state, selected[p.Plugin.Id]);
                        }
                        catch (Exception e)
                        {
                            var r = new PluginReport { Id = p.Plugin.Id };
                            r.Notes.Add(new Note(Level.Error, $"Check failed: {e.Message}"));
                            reports[p.Plugin.Id] = r;
                        }
                    }
                }
                return new Snapshot(_steam, _game, _gameProblem, state, reports, _launchOptions);
            });
            Apply(snap);
        }
        finally
        {
            _refreshing = false;
        }
    }

    public void Apply(Snapshot s)
    {
        bool wasRunning = _state.Running;
        _steam = s.Steam;
        _game = s.Game;
        _gameProblem = s.GameProblem;
        _state = s.State;
        _launchOptions = s.SteamLaunchOptions;
        foreach (var p in Plugins)
        {
            if (s.Reports.TryGetValue(p.Plugin.Id, out var r))
                p.Apply(r);
        }

        if (s.Game is null)
        {
            Subtitle = s.GameProblem ?? "Space Engineers 2 was not found";
            GameStatus = "Not found";
            GameLevel = Level.Error;
        }
        else
        {
            Subtitle = s.Game.Root + (s.Game.BuildId is { } b ? $"  ·  build {b}" : "");
            if (s.State.Running)
            {
                var up = s.State.Uptime(_machine.Now);
                GameStatus = up is { } u ? $"Running · {Duration(u)}" : "Running";
                GameLevel = Level.Ok;
            }
            else if (_machine.Now - _launchedAt < TimeSpan.FromSeconds(20))
            {
                GameStatus = "Starting through Steam";
                GameLevel = Level.Info;
            }
            else
            {
                GameStatus = "Not running";
                GameLevel = Level.Info;
            }
        }
        if (wasRunning != s.State.Running)
        {
            Raise(nameof(GameRunning));
            if (wasRunning)
                AddLog("Space Engineers 2 closed");
        }
        UpdatePlan();
    }

    private LaunchPlan? Plan()
    {
        if (_game is null)
            return null;
        var chosen = Plugins.Where(p => p.IsOn && p.Report is not null).Select(p => p.Report!);
        return LaunchPlan.Build(_steam, _game, _state, chosen, _launchOptions);
    }

    private void UpdatePlan()
    {
        var plan = Plan();
        var on = Plugins.Where(p => p.IsOn).Select(p => p.Name).ToList();
        LaunchDetail = on.Count == 0 ? "Vanilla - no plugins" : "With " + string.Join(" + ", on);
        CommandLine = plan?.CommandLine ?? "";
        var notes = new List<NoteVm>();
        if (plan is not null)
        {
            notes.AddRange(plan.Blockers.Where(b => !b.Contains("already running")).Select(b => new NoteVm(Level.Error, b)));
            notes.AddRange(plan.Warnings.Select(w => new NoteVm(Level.Warn, w)));
        }
        if (!LaunchNotes.SequenceEqual(notes))
        {
            LaunchNotes.Clear();
            foreach (var n in notes)
                LaunchNotes.Add(n);
        }
        Raise(nameof(CanLaunch));
        Raise(nameof(LaunchLabel));
        CommandManager.InvalidateRequerySuggested();
    }

    public void SelectionChanged(PluginVm p, bool on)
    {
        _settings.Plugins[p.Plugin.Id] = on;
        try
        {
            _settings.Save(_settingsPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AddLog($"Could not save settings: {e.Message}");
        }
        UpdatePlan();
    }

    private async Task LaunchAsync()
    {
        var ctx = Context;
        if (ctx is null || Busy)
            return;
        Busy = true;
        Raise(nameof(LaunchLabel));
        try
        {
            foreach (var p in Plugins.Where(p => p.IsOn))
                await p.Plugin.PrepareLaunchAsync(ctx, AddLog, CancellationToken.None);
            await RefreshAsync(force: false);
            var plan = Plan();
            if (plan is null || !plan.CanLaunch)
            {
                AddLog("Cannot launch: " + string.Join("; ", plan?.Blockers ?? ["the game was not found"]));
                return;
            }
            plan.Start();
            _launchedAt = _machine.Now;
            AddLog($"Launching Space Engineers 2 {(plan.Plugins.Count == 0 ? "without plugins" : "with " + string.Join(", ", plan.Plugins.Select(Path.GetFileName)))}");
        }
        catch (Exception e)
        {
            AddLog($"Launch failed: {e.Message}");
        }
        finally
        {
            Busy = false;
            Raise(nameof(LaunchLabel));
            UpdatePlan();
        }
    }

    public async void RunAction(PluginVm p, PluginAction a)
    {
        var ctx = Context;
        if (ctx is null || Busy)
            return;
        Busy = true;
        AddLog($"{p.Name}: {a.Label}");
        try
        {
            await p.Plugin.RunActionAsync(a.Id, ctx, line => Application.Current.Dispatcher.BeginInvoke(() => AddLog(line)), CancellationToken.None);
            AddLog($"{p.Name}: done");
        }
        catch (Exception e)
        {
            AddLog($"{p.Name}: {e.Message}");
        }
        finally
        {
            Busy = false;
            await RefreshAsync(force: true);
        }
    }

    public void AddLog(string line)
    {
        Log.Add($"{_machine.Now:HH:mm:ss}  {line}");
        while (Log.Count > 300)
            Log.RemoveAt(0);
    }

    private static void Open(string? path)
    {
        if (path is not null && Directory.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose();
    }

    private static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min" : "just started";
}
