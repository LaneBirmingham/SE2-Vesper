using System.Diagnostics;
using System.Text.Json.Nodes;
using Vesper.Companion.Jobs;
using Vesper.Companion.Processes;

namespace Vesper.Companion.Tests;

// These tests steer the fake agent through process-wide environment variables, which every job started meanwhile
// inherits: they run one at a time with the other tests that start jobs.
[Collection("fake agent jobs")]
public class JobTests
{
    static JobManager Manager(TempDir d, Config? cfg = null, Action? onChange = null, Func<Job, Task>? done = null,
        JobCli? cli = null, ChildProcesses? children = null) =>
        new(cfg ?? new Config(), cli ?? new JobCli(d.Path), Path.Combine(d.Path, "jobs"), onChange ?? (() => { }),
            done ?? (_ => Task.CompletedTask), children);

    [Fact]
    public void Job_activity_lines()
    {
        Assert.Equal("vesper mission check", JobEvents.ShortCommand("cd /e/x && vesper mission check C:/tmp/a.json"));
        Assert.Equal("vesper live grid", JobEvents.ShortCommand("vesper --json live grid \"Red Ship\" | head"));
        Assert.Equal("vesper link status", JobEvents.ShortCommand("\"C:/My Games/SE2Vesper/vesper.exe\" link status"));
        Assert.Equal("vesper info Bullfrog", JobEvents.ShortCommand("./vesper.cmd info Bullfrog"));
        var ev = JsonNode.Parse("""
            {"type": "assistant", "message": {"content": [
                {"type": "text", "text": "Let me check."},
                {"type": "tool_use", "name": "Bash", "input": {"command": "C:/Games/SE2Vesper/vesper.exe holo status"}}]}}
            """);
        Assert.Equal("vesper holo status", JobEvents.Describe(ev));
        Assert.Null(JobEvents.Describe(JsonNode.Parse("""{"type": "user"}""")));
        Assert.Equal("read spec.json", JobEvents.Describe(JsonNode.Parse(
            """{"type": "assistant", "message": {"content": [{"type": "tool_use", "name": "Read", "input": {"file_path": "C:\\x\\spec.json"}}]}}""")));
        var job = new Job(1, "L", "T", situation: "X");
        var brief = WorkerBrief.Format(job, "S", "vesper");
        Assert.DoesNotContain("{", brief.Split("Job:")[1]);
    }

    [Fact]
    public void The_brief_names_the_cli_it_is_given()
    {
        var job = new Job(2, "Ram Run", "fly into the rock at full speed", "Red Ship", "ship 'Red Ship' ...");
        var brief = WorkerBrief.Format(job, "C:/data/jobs", "vesper-dev");
        Assert.Contains("`vesper-dev ...` CLI (live game", brief);
        Assert.Contains("Write tool to C:/data/jobs/<name>.json, run\n  `vesper-dev mission check <file>`", brief);
        Assert.Contains("Job: Ram Run (ship: Red Ship)\nfly into the rock at full speed\n", brief);
        Assert.Contains("{\"ahead\": m, \"right\": m, \"up\": m}", brief); // the template's {{ }} are plain braces
        var exe = WorkerBrief.Format(job, "C:/data/jobs", "vesper");
        Assert.Contains("`vesper mission check <file>`", exe);
    }

    [Fact]
    public void Jobs_pin_model_and_effort()
    {
        using var d = new TempDir();
        var cmd = Manager(d).Command(new Job(1, "x", "y"));
        Assert.Equal("claude-opus-5-5", cmd[cmd.IndexOf("--model") + 1]);
        Assert.Equal("low", cmd[cmd.IndexOf("--effort") + 1]);
        cmd = Manager(d, new Config { AgentModel = "", AgentEffort = "" }).Command(new Job(1, "x", "y"));
        Assert.DoesNotContain("--model", cmd);
        Assert.DoesNotContain("--effort", cmd);
    }

    [Fact]
    public void Jobs_run_lean_with_the_situation_in_the_brief()
    {
        using var d = new TempDir();
        var jm = Manager(d);
        var cmd = jm.Command(new Job(1, "x", "y"));
        // no MCP servers, no user plugins/hooks, only the tools it needs; the prompt goes in on stdin
        Assert.Contains("--strict-mcp-config", cmd);
        Assert.Equal("project,local", cmd[cmd.IndexOf("--setting-sources") + 1]);
        Assert.Equal("Bash,Read,Write,Edit,Grep,Glob,Skill", cmd[cmd.IndexOf("--tools") + 1]);
        Assert.StartsWith("--", cmd[cmd.IndexOf("-p") + 1]);
        Assert.Contains("Bash(vesper:*)", cmd);
        var prompt = jm.Prompt(new Job(2, "Ram Run", "fly into the rock at full speed", situation: "ship 'Red Ship' ..."));
        Assert.Contains("ship 'Red Ship' ...", prompt);
        Assert.Contains("fly into the rock", prompt);
        Assert.Contains("300 m/s", prompt); // top speed
        Assert.Contains("{\"do\": \"path\"", prompt); // and the mission reference
    }

    [Fact]
    public void A_cli_command_the_settings_do_not_list_is_allowed_too()
    {
        using var d = new TempDir();
        var cmd = Manager(d, cli: new JobCli(d.Path, "C:/Vesper/vesper.exe")).Command(new Job(1, "x", "y"));
        Assert.Contains("Bash(C:/Vesper/vesper.exe:*)", cmd);
    }

    [Fact]
    public async Task One_job_per_ship_and_ships_plan_side_by_side()
    {
        using var d = new TempDir();
        var jm = Manager(d);
        jm.Runner = job =>
        {
            job.State = "running";
            return Task.CompletedTask;
        };
        var a = jm.Start("Scout Survey", "plan a survey", ship: "Scout");
        var b = jm.Start("Miner Run", "plan a run", ship: "Miner"); // another ship: runs alongside
        var e = Assert.Throws<InvalidOperationException>(() => jm.Start("Scout Again", "plan it again", ship: " scout "));
        Assert.Contains("already working on Scout", e.Message);
        jm.Start("Ship Setup", "set up hotbars"); // not about one ship: no limit per ship
        await Task.Yield();
        Assert.Equal(("Scout", "Miner"), (a.Ship, b.Ship));
        Assert.Equal("Scout", (string)a.View()["ship"]!);
        var prompt = jm.Prompt(a);
        Assert.Contains("Job: Scout Survey (ship: Scout)", prompt);
        Assert.Contains("One ship per job", prompt);
        await jm.CancelAsync(a.Id);
        jm.Start("Scout Again", "plan it again", ship: "Scout"); // free again once its job ended
        Assert.Throws<InvalidOperationException>(() => jm.Start("Fifth", "too many")); // max_jobs 3
    }

    // ------------------------------------------------------------------ the agent itself (the fake Claude Code)

    static Config FakeAgent(int timeout = 1800)
    {
        var fake = TestEnv.FakeClaude;
        return new Config { Agent = fake[0], JobTimeoutS = timeout };
    }

    [Fact]
    public async Task A_job_runs_the_agent_and_reports_back()
    {
        if (TestEnv.FakeClaude.Count > 1) return; // needs the fake as an exe of its own
        using var d = new TempDir();
        var record = d.File("record.json");
        Environment.SetEnvironmentVariable("FAKE_CLAUDE_RECORD", record);
        var finished = new TaskCompletionSource<Job>();
        var activities = new List<string>();
        Job? job = null;
        var bin = Path.Combine(d.Path, "bin");
        var jm = Manager(d, FakeAgent(), () => { if (job is not null) lock (activities) activities.Add(job.Activity); },
            j => { finished.TrySetResult(j); return Task.CompletedTask; }, new JobCli(d.Path, "vesper", bin));
        try
        {
            job = jm.Start("Orbit Plan", "plan an orbit", "the situation", ship: "Scout");
            var done = await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("done", done.State);
            Assert.Equal("finished", done.Activity);
            Assert.Equal("The plan is on the table, waiting for your go.", done.Report);
            Assert.Equal(0.02, done.CostUsd);
            Assert.NotNull(done.Ended);
            lock (activities) Assert.Contains("vesper mission check", activities);
            var r = JsonNode.Parse(File.ReadAllText(record))!;
            Assert.Equal(Path.GetFullPath(d.Path).TrimEnd('\\'), ((string)r["cwd"]!).TrimEnd('\\'));
            Assert.Equal(bin, (string)r["path_first"]!);
            Assert.Null(r["claudecode"]);
            Assert.Contains("Job: Orbit Plan (ship: Scout)", (string)r["brief"]!);
            var log = Directory.GetFiles(Path.Combine(d.Path, "jobs"), "job-*-1.jsonl").Single();
            var lines = File.ReadAllLines(log);
            Assert.Contains(lines, l => l.Contains("\"type\":\"result\""));
            Assert.Contains("fake claude: a line on stderr", lines);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_CLAUDE_RECORD", null);
        }
    }

    [Fact]
    public async Task A_failing_agent_is_a_failed_job_with_its_reason()
    {
        if (TestEnv.FakeClaude.Count > 1) return;
        using var d = new TempDir();
        var finished = new List<Job>();
        var jm = Manager(d, FakeAgent(), done: j => { lock (finished) finished.Add(j); return Task.CompletedTask; });
        var a = jm.Start("Broken", "FAIL please");
        var b = jm.Start("Gone", "EXIT please");
        Assert.True(await TestEnv.Eventually(() => { lock (finished) return finished.Count == 2; }, 30));
        Assert.Equal(("failed", "it broke"), (a.State, a.Report));
        Assert.Equal(("failed", "the agent exited with code 2"), (b.State, b.Report));
    }

    static bool Alive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    static async Task<(int Agent, int Child)> Pids(string file)
    {
        Assert.True(await TestEnv.Eventually(() => File.Exists(file) && File.ReadAllText(file).Contains(' '), 30));
        var parts = File.ReadAllText(file).Split(' ');
        return (int.Parse(parts[0]), int.Parse(parts[1]));
    }

    [Fact]
    public async Task Cancelling_a_job_ends_the_agent_and_everything_it_started()
    {
        if (TestEnv.FakeClaude.Count > 1) return;
        using var d = new TempDir();
        var pidFile = d.File("pids.txt");
        var finished = false;
        var jm = Manager(d, FakeAgent(), done: _ => { finished = true; return Task.CompletedTask; });
        Environment.SetEnvironmentVariable("FAKE_CLAUDE_PIDS", pidFile);
        try
        {
            var job = jm.Start("Sleeper", "SLEEP please");
            var (agent, child) = await Pids(pidFile);
            Assert.True(await jm.CancelAsync(job.Id));
            Assert.Equal("cancelled", job.State);
            Assert.True(await TestEnv.Eventually(() => !Alive(agent) && !Alive(child)));
            Assert.True(await TestEnv.Eventually(() => job.Ended is not null));
            Assert.False(finished); // a cancelled job does not report back
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_CLAUDE_PIDS", null);
        }
    }

    [Fact]
    public async Task A_job_past_its_time_is_stopped()
    {
        if (TestEnv.FakeClaude.Count > 1) return;
        using var d = new TempDir();
        var pidFile = d.File("pids.txt");
        var finished = new TaskCompletionSource<Job>();
        var jm = Manager(d, FakeAgent(timeout: 2), done: j => { finished.TrySetResult(j); return Task.CompletedTask; });
        Environment.SetEnvironmentVariable("FAKE_CLAUDE_PIDS", pidFile);
        try
        {
            jm.Start("Sleeper", "SLEEP please");
            var (agent, child) = await Pids(pidFile);
            var job = await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(("failed", "timed out", "it ran past 2 s"), (job.State, job.Activity, job.Report));
            Assert.True(await TestEnv.Eventually(() => !Alive(agent) && !Alive(child)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_CLAUDE_PIDS", null);
        }
    }

    [Fact]
    public async Task Her_child_processes_die_with_their_job_object()
    {
        if (!OperatingSystem.IsWindows() || TestEnv.FakeClaude.Count > 1) return;
        using var d = new TempDir();
        var pidFile = d.File("pids.txt");
        var children = new ChildProcesses();
        Assert.True(children.Contained);
        var psi = new ProcessStartInfo(TestEnv.FakeClaude[0]) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("stream-json");
        psi.Environment["FAKE_CLAUDE_PIDS"] = pidFile;
        var p = children.Start(psi);
        p.StandardInput.Write("SLEEP please");
        p.StandardInput.Close();
        _ = p.StandardOutput.ReadToEndAsync();
        var (agent, child) = await Pids(pidFile);
        Assert.Equal(p.Id, agent);
        children.Dispose(); // what happens to them when the game exits, even by a crash
        Assert.True(await TestEnv.Eventually(() => !Alive(agent) && !Alive(child)));
    }
}
