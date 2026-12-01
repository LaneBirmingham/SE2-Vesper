using System.Diagnostics;
using SE2Launcher.Core.Plugins;

namespace SE2Launcher.Core;

/// <summary>
/// How the game gets started: <c>steam.exe -applaunch 1133870 -plugins:a.dll;b.dll</c>. The game's PluginHost reads
/// the first <c>-plugins:</c> argument and splits it on ';' (Keen.VRage.Core.Plugins.PluginHost.LoadPluginsFromArgs),
/// so every plugin rides in one argument and nothing in the game folder changes: starting the game from Steam as
/// usual runs it without them.
/// </summary>
public sealed record LaunchPlan(string FileName, IReadOnlyList<string> Args, IReadOnlyList<string> Plugins, IReadOnlyList<string> Blockers, IReadOnlyList<string> Warnings)
{
    public bool CanLaunch => Blockers.Count == 0;

    public string CommandLine => $"steam -applaunch {Steam.Se2AppId}" + (Plugins.Count > 0 ? " " + Args[^1] : "");

    public static LaunchPlan Build(Steam? steam, GameInstall game, GameState state, IEnumerable<PluginReport> selected, string? steamLaunchOptions)
    {
        var blockers = new List<string>();
        var warnings = new List<string>();
        if (steam is null || !File.Exists(steam.Exe))
            blockers.Add("Steam is not installed");
        if (state.Running)
            blockers.Add("Space Engineers 2 is already running");

        var plugins = new List<string>();
        foreach (var r in selected)
        {
            if (r.EntryDll is null)
            {
                blockers.Add($"{r.Id} cannot load yet");
                continue;
            }
            foreach (string dll in r.EntryDll.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!plugins.Contains(dll, StringComparer.OrdinalIgnoreCase))
                    plugins.Add(dll);
            }
        }
        if (plugins.Any(p => p.Contains(' ')))
            warnings.Add("A plugin path has spaces in it; Steam may split it");
        if (steamLaunchOptions is { } lo && lo.Contains("-plugins:", StringComparison.OrdinalIgnoreCase))
            warnings.Add("Steam's own launch options for the game set -plugins: too; the game uses only one of them. Clear them in Steam (game Properties)");
        if (steamLaunchOptions is { } lo2 && lo2.Contains("-noDevPlugins", StringComparison.OrdinalIgnoreCase))
            warnings.Add("Steam's launch options include -noDevPlugins");

        var args = new List<string> { "-applaunch", Steam.Se2AppId.ToString() };
        if (plugins.Count > 0)
            args.Add("-plugins:" + string.Join(';', plugins));
        return new LaunchPlan(steam?.Exe ?? "steam.exe", args, plugins, blockers, warnings);
    }

    public void Start()
    {
        if (!CanLaunch)
            throw new InvalidOperationException(string.Join("; ", Blockers));
        var psi = new ProcessStartInfo(FileName) { UseShellExecute = false };
        foreach (string a in Args)
            psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }
}
