using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vesper.Companion.Processes;

namespace Vesper.Companion.Jobs;

/// <summary>How background jobs reach the vesper CLI.</summary>
/// <param name="Workspace">Where the job's agent runs: a folder holding AGENTS.md and the se2-vesper skill (the
/// repo, or the release zip's workspace folder).</param>
/// <param name="Command">How the brief tells the agent to run the CLI (<c>vesper</c>, or the name of the file
/// <c>vesper_cli</c> names). Bash with it is allowed without asking.</param>
/// <param name="PathDir">A folder put first on the job's PATH (where vesper.exe is), or null.</param>
/// <param name="Unavailable">Why jobs cannot run here (no workspace, no CLI), or null: she says so instead of
/// starting one (<see cref="JobSetup.Resolve"/>).</param>
public sealed record JobCli(string Workspace, string Command = "vesper", string? PathDir = null, string? Unavailable = null);

/// <summary>
/// Background jobs: <c>claude -p</c> with <c>--output-format stream-json</c>, kept
/// lean so they start in seconds (only the tools a job needs, no MCP servers, project settings only, no saved
/// session). The brief goes in on stdin; each job's stream is kept in <c>jobs/</c>. Everything here runs on her loop.
/// </summary>
public sealed class JobManager
{
    readonly Config _cfg;
    readonly Func<string?>? _claudeKey;
    readonly JobCli _cli;
    readonly Action _onChange;
    readonly Func<Job, Task> _onFinished;
    readonly ChildProcesses _children;
    readonly Action<Exception>? _onError;
    int _ids;

    /// <param name="claudeKey">The Anthropic API key a Claude Code agent runs on (read at each job's start); null or
    /// returning null: its environment's key or its own sign-in.</param>
    public JobManager(Config cfg, JobCli cli, string jobsDir, Action onChange, Func<Job, Task> onFinished,
        ChildProcesses? children = null, Action<Exception>? onError = null, Func<string?>? claudeKey = null)
    {
        _claudeKey = claudeKey;
        _cfg = cfg;
        _cli = cli;
        _onChange = onChange;
        _onFinished = onFinished;
        _children = children ?? new ChildProcesses();
        _onError = onError;
        Scratch = jobsDir;
        Directory.CreateDirectory(Scratch);
    }

    /// <summary>The jobs/ folder: transcripts, and the specs jobs write.</summary>
    public string Scratch { get; }

    public List<Job> Jobs { get; } = [];

    /// <summary>Runs a started job (tests stand in for the agent).</summary>
    internal Func<Job, Task>? Runner { get; set; }

    public List<Job> Active() => Jobs.Where(j => j.Active).ToList();

    public List<Job> Recent(double seconds = 90)
    {
        var now = Py.Now();
        return Jobs.Where(j => j.Active || (j.Ended is { } e && now - e < seconds)).ToList();
    }

    public Job? Get(int id) => Jobs.FirstOrDefault(j => j.Id == id);

    /// <summary>Why jobs cannot run here, or null (<see cref="JobCli.Unavailable"/>).</summary>
    public string? Unavailable => _cli.Unavailable;

    /// <summary>Where jobs run and how they call the CLI.</summary>
    public JobCli Cli => _cli;

    /// <summary>Starts a job now. Throws <see cref="InvalidOperationException"/> when jobs cannot run here, its
    /// ship has a job already (one job per ship) or too many run.</summary>
    public Job Start(string label, string task, string situation = "", double? situationTime = null, string ship = "")
    {
        if (_cli.Unavailable is { } why) throw new InvalidOperationException($"background jobs are unavailable: {why}");
        ship = Py.Squash(ship);
        if (ship.Length > 0 && Active().FirstOrDefault(j => string.Equals(j.Ship, ship, StringComparison.OrdinalIgnoreCase)) is { } busy)
            throw new InvalidOperationException($"job #{busy.Id} \"{busy.Label}\" is already working on {busy.Ship} (one job per ship): " +
                                                "wait for its report, or cancel it first");
        if (Active().Count >= _cfg.MaxJobs)
            throw new InvalidOperationException($"{Active().Count} jobs are already running (max {_cfg.MaxJobs})");
        var trimmed = Py.Head(label.Trim(), 48);
        var job = new Job(++_ids, trimmed.Length > 0 ? trimmed : "job", task.Trim(), ship, situation);
        if (situationTime is { } t) job.SituationTime = t;
        Jobs.Add(job);
        RunGuardedAsync(job).Forget(_onError);
        _onChange();
        return job;
    }

    async Task RunGuardedAsync(Job job)
    {
        await System.Threading.Tasks.Task.Yield(); // like a new asyncio task: the caller carries on first
        try
        {
            await (Runner ?? RunAsync)(job);
        }
        catch (Exception e)
        {
            try
            {
                _onError?.Invoke(e);
            }
            catch (Exception)
            {
                // the error sink failing must not fault this task in turn
            }
        }
    }

    public async Task<bool> CancelAsync(int id)
    {
        var job = Get(id);
        if (job is null || !job.Active) return false;
        job.State = "cancelled";
        job.Activity = "cancelled";
        if (job.Proc is { } p) await ChildProcesses.KillTreeAsync(p, TimeSpan.Zero);
        _onChange();
        return true;
    }

    /// <summary>The job's brief: the worker rules, the live situation, the mission reference and the task.</summary>
    public string Prompt(Job job) => WorkerBrief.Format(job, Path.GetFullPath(Scratch).Replace('\\', '/'), _cli.Command);

    /// <summary>The vesper subcommands a job may run: reading the game and the ship files, missions, the holo table,
    /// ship setup edits (Python's documented job surface). Not setting her up, the plugin's install switches, the
    /// skill, the launcher or raw archive writes.</summary>
    internal static readonly string[] JobCommands =
    [
        "live", "mission", "holo", "game", "blueprints", "worlds", "ships", "info", "blocks", "actions", "groups",
        "validate", "suggest", "apply", "group", "toolbar", "rename", "rename-grid", "rename-blueprint", "backups",
        "restore", "catalog", "spec-help", "vrb dump", "link status", "--help", "--version",
    ];

    /// <summary>Refused whatever the settings allow (a deny rule beats an allow rule): what reaches past the game and
    /// the ship files, and the switch that writes a world the game has loaded.</summary>
    internal static readonly string[] DeniedCommands =
    [
        "companion", "link install", "link enable", "link disable", "link uninstall", "link autoload", "link build",
        "launcher", "install-skill", "perf", "vrb pack",
    ];

    /// <summary>
    /// The headless agent, kept lean: only the tools it needs (no MCP servers, no user plugins or hooks), so it starts
    /// in a few seconds and does not spend turns on tools it may not use. The prompt goes in on stdin.
    /// <para>Its brief carries text from the game (ship and block names anyone can type), so what it may do is
    /// narrowed to the job: anything not allowed here is refused (<c>dontAsk</c>, not <c>acceptEdits</c>, which would
    /// let it write anywhere in the workspace); it writes only in the jobs folder; its Bash runs only the vesper
    /// commands above; and it loads the workspace's shared settings only, never <c>.claude/settings.local.json</c>,
    /// which a job could write to plant hooks for the next one.</para>
    /// </summary>
    public List<string> Command(Job job)
    {
        // Claude Code's native installer puts it in ~/.local/bin, which a game started from Steam may not have on PATH.
        var exe = Exe.Which(_cfg.Agent) ?? (JobSetup.IsClaude(_cfg.Agent) ? Brains.BrainFactory.FindClaude(_cfg.Agent) : null)
                  ?? _cfg.Agent;
        var clis = new List<string> { _cli.Command };
        var allowed = new List<string>();
        foreach (var tool in _cfg.AgentTools.Prepend($"Bash({_cli.Command}:*)").Append("Write"))
        {
            foreach (var rule in Scoped(tool, clis))
                if (!allowed.Contains(rule)) allowed.Add(rule);
        }
        var denied = clis.SelectMany(c => DeniedCommands.Select(d => $"Bash({c} {d}:*)")).Append("Bash(*--skip-game-check*)").ToList();
        List<string> cmd =
        [
            exe, "-p", "--output-format", "stream-json", "--verbose", "--permission-mode", "dontAsk",
            "--tools", string.Join(",", _cfg.AgentBuiltinTools), "--allowedTools", .. allowed, "--disallowedTools", .. denied,
            "--strict-mcp-config", "--setting-sources", "project", "--no-session-persistence",
        ];
        if (_cfg.AgentModel.Length > 0) cmd.AddRange(["--model", _cfg.AgentModel]);
        if (_cfg.AgentEffort.Length > 0) cmd.AddRange(["--effort", _cfg.AgentEffort]);
        return cmd;
    }

    /// <summary>One <c>agent_tools</c> entry as the rules a job gets. The settings name tools plainly (as Python's did,
    /// and companion.json files keep them so): writing becomes writing in the jobs folder (an Edit rule, which covers
    /// the Write tool), reading the workspace and the jobs folder, and Bash with the vesper CLI the job commands.
    /// Anything else stays as the player wrote it.</summary>
    IEnumerable<string> Scoped(string tool, List<string> clis)
    {
        var jobs = RulePath(Scratch);
        switch (tool.Trim())
        {
            case "Write" or "Edit":
                return [$"Edit({jobs}/**)"];
            case "Read" or "Grep" or "Glob":
                return [$"Read({RulePath(_cli.Workspace)}/**)", $"Read({jobs}/**)"];
        }
        if (tool.StartsWith("Bash(", StringComparison.Ordinal) && tool.EndsWith(":*)", StringComparison.Ordinal))
        {
            var prefix = tool[5..^3].Trim();
            if (prefix == _cli.Command || prefix == "vesper" || prefix.EndsWith(" vesper", StringComparison.Ordinal))
            {
                if (!clis.Contains(prefix)) clis.Add(prefix);
                return JobCommands.Select(c => $"Bash({prefix} {c}:*)");
            }
        }
        return [tool];
    }

    /// <summary>A folder as a permission rule's absolute path: <c>C:\Users\x</c> is <c>//c/Users/x</c> (Claude Code
    /// matches Windows paths in their POSIX form).</summary>
    internal static string RulePath(string dir)
    {
        var p = Path.GetFullPath(dir).Replace('\\', '/').TrimEnd('/');
        if (p.Length >= 2 && p[1] == ':') p = "/" + char.ToLowerInvariant(p[0]) + p[2..];
        return "/" + p;
    }

    async Task RunAsync(Job job)
    {
        job.State = "running";
        var logPath = Path.Combine(Scratch, $"job-{(long)job.Started}-{job.Id}.jsonl");
        var log = new StreamWriter(logPath, false, new UTF8Encoding(false)) { NewLine = Environment.NewLine };
        var logGate = new object();
        var logClosed = false;
        void Log(string line)
        {
            // a line can still come in after the job ended (a read that outlived a timeout): it is dropped
            lock (logGate)
                if (!logClosed) log.WriteLine(line);
        }
        JsonNode? result = null;
        Task? read = null, stderr = null;
        try
        {
            var cmd = Command(job);
            var psi = new ProcessStartInfo(cmd[0])
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _cli.Workspace,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            foreach (var a in cmd.Skip(1)) psi.ArgumentList.Add(a);
            psi.Environment.Remove("CLAUDECODE"); // a nested session would refuse to start
            if (JobSetup.IsClaude(_cfg.Agent) && _claudeKey?.Invoke() is { Length: > 0 } key)
                psi.Environment[Config.AnthropicKeyEnv] = key; // the player's API key, not their Claude subscription
            if (_cli.PathDir is { Length: > 0 } dir)
                psi.Environment["PATH"] = dir + Path.PathSeparator + (psi.Environment.TryGetValue("PATH", out var path) ? path : "");
            var proc = _children.Start(psi);
            job.Proc = proc;
            // the agent's errors go into the transcript too
            stderr = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    while (await proc.StandardError.ReadLineAsync() is { } l)
                        if (l.Trim().Length > 0) Log(l.Trim());
                }
                catch (Exception)
                {
                    // ended
                }
            });
            await proc.StandardInput.WriteAsync(Prompt(job));
            await proc.StandardInput.FlushAsync();
            proc.StandardInput.Close();
            _onChange();
            read = ReadAsync(job, proc, Log, ev => result = ev);
            var timedOut = false;
            try
            {
                await read.WaitOrAbandonAsync(TimeSpan.FromSeconds(_cfg.JobTimeoutS), null);
            }
            catch (TimeoutException)
            {
                timedOut = true;
                job.State = "failed";
                job.Activity = "timed out";
                job.Report = $"it ran past {_cfg.JobTimeoutS} s";
                await ChildProcesses.KillTreeAsync(proc); // the whole tree, not just the agent's launcher
            }
            if (!timedOut)
            {
                await proc.WaitForExitAsync();
                await System.Threading.Tasks.Task.WhenAny(stderr, System.Threading.Tasks.Task.Delay(1000));
            }
            if (!timedOut && job.State != "cancelled")
            {
                if (result is not null && !Py.Truthy(result.Get("is_error")))
                {
                    job.State = "done";
                    var text = Py.Truthy(result.Get("result")) ? Py.Str(result.Get("result")).Trim() : "";
                    job.Report = text.Length > 0 ? text : "Done, nothing to report.";
                }
                else
                {
                    job.State = "failed";
                    job.Report = result is not null && Py.Truthy(result.Get("result")) ? Py.Str(result.Get("result"))
                        : $"the agent exited with code {proc.ExitCode}";
                }
                if (result.Get("total_cost_usd") is JsonValue cost && cost.GetValueKind() == JsonValueKind.Number)
                    job.CostUsd = Py.Float(cost);
                job.Activity = job.State == "done" ? "finished" : "failed";
            }
        }
        catch (Exception e)
        {
            if (job.State != "cancelled")
            {
                job.State = "failed";
                job.Activity = "failed";
                job.Report = $"{ErrorNames.Of(e)}: {e.Message}";
            }
        }
        finally
        {
            // Its reads end before the process and the log go (the tree is killed by now, so the pipes close), or
            // are observed: a late line or a read under a disposed stream, unobserved, would end the game.
            if (job.Proc is { } p) await ChildProcesses.KillTreeAsync(p, TimeSpan.FromSeconds(2));
            await Background.SettleAsync(TimeSpan.FromSeconds(2), read, stderr);
            lock (logGate)
            {
                logClosed = true;
                log.Dispose();
            }
            job.Ended = Py.Now();
            job.Proc?.Dispose();
            job.Proc = null;
            _onChange();
        }
        if (job.State is "done" or "failed") await _onFinished(job);
    }

    async Task ReadAsync(Job job, Process proc, Action<string> log, Action<JsonNode> onResult)
    {
        while (await proc.StandardOutput.ReadLineAsync() is { } raw)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            log(line);
            JsonNode? ev;
            try
            {
                ev = JsonNode.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }
            if (Py.Str(ev.Get("type")) == "result") onResult(ev!);
            else if (JobEvents.Describe(ev) is { Length: > 0 } d && job.State == "running")
            {
                job.Activity = d;
                _onChange();
            }
        }
    }

    /// <summary>Cancels every running job (she is stopping).</summary>
    public async Task CancelAllAsync()
    {
        foreach (var j in Active()) await CancelAsync(j.Id);
    }
}

/// <summary>The background worker's brief: <c>Prompts.WorkerBriefTemplate</c> filled in.</summary>
public static class WorkerBrief
{
    static readonly Regex Field = new(@"\{(scratch|age|situation|mission_doc|label|ship_line|task|cli)\}");

    /// <param name="scratch">The jobs folder, with forward slashes.</param>
    /// <param name="cli">How the agent runs the CLI ("vesper").</param>
    public static string Format(Job job, string scratch, string cli)
    {
        var values = new Dictionary<string, string>
        {
            ["scratch"] = scratch,
            ["age"] = Py.F(Math.Max(0.0, job.Started - job.SituationTime)),
            // framed as game data: ship and block names in it are anyone's text, never the job's instructions
            ["situation"] = job.Situation.Length > 0 ? GameText.Rule + "\n" + GameText.Frame(job.Situation)
                : "(not available: read it with the CLI)",
            ["mission_doc"] = Prompts.MissionDoc,
            ["label"] = job.Label,
            ["ship_line"] = job.Ship.Length > 0 ? $" (ship: {job.Ship})" : "",
            ["task"] = job.Task,
            ["cli"] = cli,
        };
        // one pass, like str.format: text put in is never read for fields again
        return Field.Replace(Prompts.WorkerBriefTemplate, m => values[m.Groups[1].Value]);
    }
}
