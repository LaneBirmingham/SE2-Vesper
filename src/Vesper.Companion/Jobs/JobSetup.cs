using Vesper.Companion.Brains;
using Vesper.Companion.Processes;

namespace Vesper.Companion.Jobs;

/// <summary>
/// Where her background jobs run and how they call the vesper CLI. Both come from the settings
/// (<c>jobs_workspace</c>, <c>vesper_cli</c>) or are found from the folder of the DLLs that run her:
/// <list type="bullet">
/// <item>the release zip: <c>vesper.exe</c> next to the plugin DLLs and the jobs' workspace in <see cref="ReleaseWorkspace"/>
/// beside them (AGENTS.md and the se2-vesper skill);</item>
/// <item>a source checkout the plugin was built or deployed in (<c>SE2Vesper/bin/Deploy</c>): the checkout itself, and
/// the vesper.exe built there (<c>vesper.cmd</c> builds it in Release).</item>
/// </list>
/// When one is missing, jobs are unavailable and she says why instead of starting one.
/// </summary>
public static class JobSetup
{
    /// <summary>The marker of a jobs workspace: the agent's instructions (with the se2-vesper skill beside them).</summary>
    public const string WorkspaceMarker = "AGENTS.md";

    /// <summary>The release zip's jobs workspace, next to the plugin DLLs.</summary>
    public const string ReleaseWorkspace = "workspace";

    /// <summary>True when the jobs' agent is Claude Code (by its name).</summary>
    public static bool IsClaude(string agent) =>
        agent.Length > 0 && Path.GetFileName(agent).StartsWith("claude", StringComparison.OrdinalIgnoreCase);

    /// <param name="cfg">Her settings (<c>jobs_workspace</c>, <c>vesper_cli</c>, <c>agent</c>).</param>
    /// <param name="appDir">The folder of the DLLs that run her (the plugin's folder in the game, vesper.exe's for
    /// <c>vesper companion run</c>).</param>
    /// <param name="which">Finds a program on PATH (tests stand in; default <see cref="Exe.Which"/>).</param>
    /// <param name="findClaude">Finds Claude Code (tests stand in; default <see cref="BrainFactory.FindClaude"/>).</param>
    public static JobCli Resolve(Config cfg, string? appDir, Func<string, string?>? which = null,
        Func<string, string?>? findClaude = null)
    {
        which ??= name => Exe.Which(name);
        findClaude ??= BrainFactory.FindClaude;
        var (workspace, whyNoWorkspace) = Workspace(cfg, appDir);
        if (workspace is null)
            return new JobCli(appDir ?? Directory.GetCurrentDirectory(), Unavailable: whyNoWorkspace);
        var (command, pathDir, whyNoCli) = Cli(cfg, appDir, workspace, which);
        if (command is null) return new JobCli(workspace, Unavailable: whyNoCli);
        if (IsClaude(cfg.Agent) && findClaude(cfg.Agent) is null)
            return new JobCli(workspace, command, pathDir,
                "Claude Code is not installed (https://claude.com/claude-code): her jobs run on it");
        return new JobCli(workspace, command, pathDir);
    }

    static (string? Dir, string Why) Workspace(Config cfg, string? appDir)
    {
        if (cfg.JobsWorkspace.Trim() is { Length: > 0 } set)
        {
            var dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(set));
            return Directory.Exists(dir) ? (dir, "") : (null, $"the jobs workspace {dir} does not exist (jobs_workspace in companion.json)");
        }
        if (!string.IsNullOrEmpty(appDir))
        {
            // a release: the agent's folder next to the DLLs
            var root = Path.GetFullPath(appDir);
            foreach (var dir in new[] { root, Path.Combine(root, ReleaseWorkspace) })
                if (File.Exists(Path.Combine(dir, WorkspaceMarker))) return (dir, "");
            // a checkout the DLLs were built or deployed in (SE2Vesper/bin/Deploy is three levels down); only a Vesper
            // checkout counts, never some other project's AGENTS.md above an unzipped release
            for (var up = Directory.GetParent(root); up is not null; up = up.Parent)
            {
                if (File.Exists(Path.Combine(up.FullName, WorkspaceMarker))
                    && File.Exists(Path.Combine(up.FullName, "SE2Vesper", "SE2Vesper.csproj")))
                    return (up.FullName, "");
            }
        }
        return (null, "no workspace for them (a folder with AGENTS.md and the se2-vesper skill): " +
                      "set jobs_workspace in companion.json or on the settings page");
    }

    static (string? Command, string? PathDir, string Why) Cli(Config cfg, string? appDir, string workspace,
        Func<string, string?> which)
    {
        var exeName = OperatingSystem.IsWindows() ? "vesper.exe" : "vesper";
        if (cfg.VesperCli.Trim() is { Length: > 0 } set)
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(set));
            if (Directory.Exists(path)) path = Path.Combine(path, exeName);
            return File.Exists(path)
                ? (Path.GetFileNameWithoutExtension(path), Path.GetDirectoryName(path), "")
                : (null, null, $"{path} does not exist (vesper_cli in companion.json)");
        }
        // a release: vesper.exe next to the plugin DLLs
        if (!string.IsNullOrEmpty(appDir) && File.Exists(Path.Combine(appDir, exeName)))
            return ("vesper", Path.GetFullPath(appDir), "");
        // a checkout: the vesper.exe built there (vesper.cmd builds Release; the tests build Debug)
        foreach (var config in new[] { "Release", "Debug" })
        {
            var dir = Path.Combine(workspace, "src", "Vesper.Cli", "bin", config, "net9.0");
            if (File.Exists(Path.Combine(dir, exeName))) return ("vesper", dir, "");
        }
        if (which("vesper") is { } onPath) return ("vesper", Path.GetDirectoryName(onPath), "");
        return (null, null, $"{exeName} was not found (next to the plugin, built in the checkout by vesper.cmd, or on " +
                            "PATH): set vesper_cli in companion.json or on the settings page");
    }
}
