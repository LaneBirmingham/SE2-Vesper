using Vesper.Companion.Processes;

namespace Vesper.Companion.Brains;

/// <summary>Picking her chat backend from the settings (Python: <c>brain.make_brain</c>, <c>claude_brain.find_claude</c>).</summary>
public static class BrainFactory
{
    /// <summary>The Claude Code executable: on PATH (the jobs' agent when it is a Claude Code), else where its native
    /// installer puts it.</summary>
    public static string? FindClaude(string agent = "claude")
    {
        List<string> names = agent.Length > 0 && Path.GetFileName(agent).StartsWith("claude", StringComparison.OrdinalIgnoreCase)
            ? [agent] : [];
        foreach (var name in names.Append("claude"))
            if (Exe.Which(name) is { } p) return p;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin",
            OperatingSystem.IsWindows() ? "claude.exe" : "claude");
        return File.Exists(local) ? local : null;
    }

    /// <summary>The chat backend the settings ask for (<c>vesper companion setup --mode</c>). Throws
    /// <see cref="BrainUnavailableException"/> saying what is missing.</summary>
    /// <param name="findClaude">Finds Claude Code (tests stand in; default <see cref="FindClaude"/>).</param>
    /// <param name="envKeyBase">The endpoint the key in the environment is for (<see cref="Config.ApiKey"/>).</param>
    public static IBrain Make(Config cfg, IReadOnlyDictionary<string, ToolFn> tools,
        Func<CancellationToken, Task<string>> snapshot, CompanionPaths? paths = null, ICredentialStore? store = null,
        ChildProcesses? children = null, Func<string, string?>? findClaude = null, Func<string, string?>? env = null,
        string? envKeyBase = null)
    {
        if (cfg.ChatMode(store, env, envKeyBase) == "api")
        {
            if (Endpoints.BaseProblem(cfg.ApiBase) is { } bad)
                throw new BrainUnavailableException($"{bad}: `vesper companion setup --api-base URL`, or the settings page");
            var key = cfg.ApiKey(store, env, envKeyBase);
            if (key is null && !Endpoints.IsLocal(cfg.ApiBase))
                throw new BrainUnavailableException(
                    $"no API key for {cfg.ApiBase}: `vesper companion setup --mode api --key` (or set " +
                    $"{cfg.ApiKeyEnv}), or talk through Claude Code: `vesper companion setup --mode claude`");
            return new ApiBrain(cfg.ApiBase, key, cfg.ApiModel, tools, snapshot, cfg.History, cfg.RequestParams());
        }
        var exe = (findClaude ?? FindClaude)(cfg.Agent);
        if (exe is null)
            throw new BrainUnavailableException(
                "Claude Code is not installed (https://claude.com/claude-code: install it and sign in), " +
                "or give her an OpenAI-compatible endpoint: `vesper companion setup --mode api --key`");
        return new ClaudeBrain([exe], cfg.ClaudeModel, cfg.ClaudeEffort, tools, snapshot, Math.Max(4, cfg.History / 2),
            (paths ?? CompanionPaths.Default()).PersonaDir, children);
    }
}
