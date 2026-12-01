namespace SE2Launcher.Core;

/// <summary>A Space Engineers 2 install: <c>Game2/</c> (binaries) and <c>GameData/</c> under one root.</summary>
public sealed record GameInstall(string Root, string? BuildId)
{
    public const string ProcessName = "SpaceEngineers2";

    public string Game2 => Path.Combine(Root, "Game2");

    public string Exe => Path.Combine(Game2, ProcessName + ".exe");

    public string RuntimeConfig => Path.Combine(Game2, ProcessName + ".runtimeconfig.json");

    public static bool LooksLikeInstall(string dir) =>
        Directory.Exists(Path.Combine(dir, "GameData")) && File.Exists(Path.Combine(dir, "Game2", ProcessName + ".dll"));

    /// <summary>SE2_INSTALL_DIR (as the vesper CLI uses it), else the Steam library that has app 1133870.</summary>
    public static GameInstall? Find(IMachine m, Steam? steam, out string? problem)
    {
        problem = null;
        if (m.Env("SE2_INSTALL_DIR") is { Length: > 0 } env)
        {
            string root = Path.GetFullPath(env);
            if (!LooksLikeInstall(root))
            {
                problem = $"SE2_INSTALL_DIR={root} does not look like a Space Engineers 2 install";
                return null;
            }
            // <library>/steamapps/common/<dir>: the manifest sits two levels up
            string? lib = Directory.GetParent(root)?.Parent?.Parent?.FullName;
            return new GameInstall(root, lib is null ? null : Steam.ReadManifest(lib, Steam.Se2AppId)?.BuildId);
        }
        if (steam is null)
        {
            problem = "Steam was not found on this PC";
            return null;
        }
        var app = steam.FindApp(Steam.Se2AppId);
        if (app is null || !LooksLikeInstall(app.Path))
        {
            problem = "Space Engineers 2 is not installed in any Steam library";
            return null;
        }
        return new GameInstall(app.Path, app.BuildId);
    }
}

/// <summary>Whether the game runs right now.</summary>
public sealed record GameState(bool Running, int? Pid, DateTimeOffset? StartedAt)
{
    public static readonly GameState Closed = new(false, null, null);

    public static GameState Read(IMachine m)
    {
        var p = m.Processes(GameInstall.ProcessName).OrderBy(x => x.StartedAt).FirstOrDefault();
        return p is null ? Closed : new GameState(true, p.Pid, p.StartedAt);
    }

    public TimeSpan? Uptime(DateTimeOffset now) => StartedAt is { } s ? now - s : null;
}
