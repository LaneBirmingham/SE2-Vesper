using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vesper.Companion.Processes;

namespace Vesper.Companion.Jobs;

/// <summary>How background jobs reach the vesper CLI.</summary>
/// <param name="Workspace">Where the job's agent runs: a folder holding AGENTS.md and the se2-vesper skill (the
/// repo, or the release's companion folder).</param>
/// <param name="Command">How the brief tells the agent to run the CLI: <c>vesper</c>, or <c>uv run vesper</c> in a
/// Python checkout. Bash with it is allowed without asking.</param>
/// <param name="PathDir">A folder put first on the job's PATH (where vesper.exe is), or null.</param>
/// <param name="Unavailable">Why jobs cannot run here (no workspace, no CLI), or null: she says so instead of
/// starting one (<see cref="JobSetup.Resolve"/>).</param>
public sealed record JobCli(string Workspace, string Command = "vesper", string? PathDir = null, string? Unavailable = null);

/// <summary>
/// Background jobs (Python: <c>jobs.JobManager</c>): <c>claude -p</c> with <c>--output-format stream-json</c>, kept
/// lean so they start in seconds (only the tools a job needs, no MCP servers, project settings only, no saved
/// session). The brief goes in on stdin; each job's stream is kept in <c>jobs/</c>. Everything here runs on her loop.
/// </summary>
public sealed class JobManager
{
    readonly Config _cfg;
    readonly JobCli _cli;
    readonly Action _onChange;
    readonly Func<Job, Task> _onFinished;
    readonly ChildProcesses _children;
    readonly Action<Exception>? _onError;
    int _ids;

    public JobManager(Config cfg, JobCli cli, string jobsDir, Action onChange, Func<Job, Task> onFinished,
        ChildProcesses? children = null, Action<Exception>? onError = null)
    {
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
        _ = RunGuardedAsync(job);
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
            _onError?.Invoke(e);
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

    /// <summary>The headless agent, kept lean: only the tools it needs (no MCP servers, no user plugins or hooks), so it
    /// starts in a few seconds and does not spend turns on tools it may not use. The prompt goes in on stdin.</summary>
    public List<string> Command(Job job)
    {
        // Claude Code's native installer puts it in ~/.local/bin, which a game started from Steam may not have on PATH.
        var exe = Exe.Which(_cfg.Agent) ?? (JobSetup.IsClaude(_cfg.Agent) ? Brains.BrainFactory.FindClaude(_cfg.Agent) : null)
                  ?? _cfg.Agent;
        var allowed = _cfg.AgentTools.ToList();
        var cliTool = $"Bash({_cli.Command}:*)";
        if (!allowed.Contains(cliTool)) allowed.Insert(0, cliTool);
        List<string> cmd =
        [
            exe, "-p", "--output-format", "stream-json", "--verbose", "--permission-mode", "acceptEdits",
            "--tools", string.Join(",", _cfg.AgentBuiltinTools), "--allowedTools", .. allowed,
            "--strict-mcp-config", "--setting-sources", "project,local", "--no-session-persistence",
        ];
        if (_cfg.AgentModel.Length > 0) cmd.AddRange(["--model", _cfg.AgentModel]);
        if (_cfg.AgentEffort.Length > 0) cmd.AddRange(["--effort", _cfg.AgentEffort]);
        return cmd;
    }

    async Task RunAsync(Job job)
    {
        job.State = "running";
        var logPath = Path.Combine(Scratch, $"job-{(long)job.Started}-{job.Id}.jsonl");
        var log = new StreamWriter(logPath, false, new UTF8Encoding(false)) { NewLine = Environment.NewLine };
        var logGate = new object();
        void Log(string line)
        {
            lock (logGate) log.WriteLine(line);
        }
        JsonNode? result = null;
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
            if (_cli.PathDir is { Length: > 0 } dir)
                psi.Environment["PATH"] = dir + Path.PathSeparator + (psi.Environment.TryGetValue("PATH", out var path) ? path : "");
            var proc = _children.Start(psi);
            job.Proc = proc;
            // the agent's errors go into the transcript too (Python merged them into its stream)
            var stderr = System.Threading.Tasks.Task.Run(async () =>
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
            var read = ReadAsync(job, proc, Log, ev => result = ev);
            var timedOut = false;
            try
            {
                await read.WaitAsync(TimeSpan.FromSeconds(_cfg.JobTimeoutS));
            }
            catch (TimeoutException)
            {
                timedOut = true;
                job.State = "failed";
                job.Activity = "timed out";
                job.Report = $"it ran past {_cfg.JobTimeoutS} s";
                await ChildProcesses.KillTreeAsync(proc); // the whole tree: Python killed only the agent's launcher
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
            lock (logGate) log.Dispose();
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

/// <summary>The background worker's brief (Python: <c>jobs.WORKER_BRIEF</c>, filled as <c>JobManager.prompt</c> did).</summary>
public static class WorkerBrief
{
    static readonly Regex Field = new(@"\{(scratch|age|situation|mission_doc|label|ship_line|task|cli)\}");

    /// <param name="scratch">The jobs folder, with forward slashes.</param>
    /// <param name="cli">How the agent runs the CLI ("vesper", "uv run vesper").</param>
    public static string Format(Job job, string scratch, string cli)
    {
        var values = new Dictionary<string, string>
        {
            ["scratch"] = scratch,
            ["age"] = Py.F(Math.Max(0.0, job.Started - job.SituationTime)),
            ["situation"] = job.Situation.Length > 0 ? job.Situation : "(not available: read it with the CLI)",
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
