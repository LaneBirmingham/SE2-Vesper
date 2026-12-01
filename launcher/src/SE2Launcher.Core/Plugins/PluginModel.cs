namespace SE2Launcher.Core.Plugins;

public enum Level
{
    Ok,
    Info,
    Warn,
    Error,
}

public sealed record Note(Level Level, string Text);

/// <summary>Something the person can do from a plugin card ("Start VBind", "Rebuild and install").</summary>
public sealed record PluginAction(string Id, string Label, bool NeedsGameClosed = false, bool Primary = false);

/// <summary>What a plugin looks like on this PC right now.</summary>
public sealed class PluginReport
{
    public required string Id { get; init; }

    /// <summary>The DLL the game loads (-plugins:), or null when the plugin cannot load (not installed).</summary>
    public string? EntryDll { get; init; }

    public string? Version { get; init; }

    public List<Note> Notes { get; } = [];

    /// <summary>What the plugin reports from inside the running game, when it runs.</summary>
    public Note? Live { get; set; }

    public List<PluginAction> Actions { get; } = [];

    public bool Loadable => EntryDll is not null;
}

public sealed record LauncherContext(IMachine Machine, GameInstall Game, string? RepoRoot);

/// <summary>A game plugin the launcher can load: how to find it, check it and fix it.</summary>
public interface ILaunchPlugin
{
    string Id { get; }

    string Name { get; }

    string Description { get; }

    /// <summary>Cheap enough to run every second: file checks and live status, no hashing or process starts.</summary>
    PluginReport Inspect(LauncherContext ctx, GameState game, bool selected);

    /// <summary>Called just before the game starts with this plugin (start a companion app, say).</summary>
    Task PrepareLaunchAsync(LauncherContext ctx, Action<string> log, CancellationToken ct) => Task.CompletedTask;

    Task RunActionAsync(string actionId, LauncherContext ctx, Action<string> log, CancellationToken ct);
}
