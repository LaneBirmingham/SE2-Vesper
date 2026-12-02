using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Vesper.Cli.Args;
using Vesper.Companion;
using Vesper.Core.Json;
using PyJson = Vesper.Core.Json.PyJson;
using Vesper.Core.Link;
using Config = Vesper.Companion.Config;

namespace Vesper.Cli.Commands;

/// <summary>
/// <c>vesper perf</c>: is Vesper costing the game frames? Switch her parts off and on while the game runs, and watch
/// (Python: perf.py; the parts and what the status shows are in <see cref="HelpTexts.PerfDoc"/>).
/// </summary>
public static class PerfCommands
{
    public static readonly string[] Parts = ["holo", "hud", "voice"];

    internal static void Register(SubParsers sub)
    {
        var p = sub.Add("perf", "is Vesper costing frames? switch her parts off/on live and watch the game's pace",
            HelpTexts.PerfDoc, raw: true);
        p.Add("state", nargs: Nargs.Optional, choices: ["on", "off", "status"], @default: "status");
        p.Add("parts", nargs: Nargs.ZeroOrMore, help: $"which parts (default all): {string.Join(", ", Parts)}");
        p.Add("--watch", kind: ArgKind.StoreTrue, help: "keep printing the pace every 10 s");
        p.Add("--every", type: ArgType.Float, @default: 10.0, help: ArgParser.Suppress);
        p.SetDefault("fn", (CommandFn)Perf);
    }

    /// <summary>Switches the parts (all by default). Returns a line per part that did not switch, empty when all did.
    /// <paramref name="call"/> is the link call (the pipe, 4 s); <paramref name="configFile"/> her settings file.</summary>
    public static List<string> Switch(bool on, IReadOnlyList<string>? parts, Func<string, (string, object?)[], object?> call,
        string? configFile = null)
    {
        parts = parts is { Count: > 0 } ? parts : Parts;
        var problems = new List<string>();
        var game = new[] { "holo", "hud" }.Where(parts.Contains).Select(p => (p, (object?)on)).ToArray();
        if (game.Length > 0)
        {
            try
            {
                call("link.features", game);
            }
            catch (LinkException e)
            {
                var msg = e.Message;
                if (msg.Contains("unknown method"))
                    msg = "the plugin in the running game is older than this switch: install the new one (`vesper link " +
                          "install`, game closed) and it works from the next start";
                problems.Add($"{string.Join("/", game.Select(g => g.p))}: {msg}");
            }
        }
        if (parts.Contains("voice")) Config.SaveLive(new JsonObject { ["paused"] = !on }, configFile);
        return problems;
    }

    /// <summary>The running companion's pid and its CPU use over <paramref name="seconds"/> (percent of one core).</summary>
    static (int? Pid, double? Cpu) CompanionCpu(double seconds = 1.0)
    {
        var pid = CompanionInstance.Running(CompanionPaths.Default().PidFile);
        if (pid is null || !OperatingSystem.IsWindows()) return (pid, null);
        var h = OpenProcess(0x1000, false, pid.Value);
        if (h == IntPtr.Zero) return (pid, null);
        try
        {
            long Busy()
            {
                GetProcessTimes(h, out _, out _, out var k, out var u);
                return k + u; // 100 ns units
            }
            var a = Busy();
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
            var b = Busy();
            var dt = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalSeconds;
            return (pid, Math.Round((b - a) / 1e7 / dt * 100, 1, MidpointRounding.ToEven));
        }
        finally
        {
            CloseHandle(h);
        }
    }

    static JsonDict Status(Cli cli, double sampleS = 1.0)
    {
        var o = new JsonDict();
        try
        {
            using var c = cli.NewLink();
            o["link"] = c.Call("link.status", null, TimeSpan.FromSeconds(4));
        }
        catch (LinkException e)
        {
            o["link_error"] = e.Message;
        }
        var (pid, cpu) = CompanionCpu(sampleS);
        o["companion"] = new JsonDict { ["pid"] = pid is { } p ? (long)p : null, ["cpu_percent"] = cpu, ["paused"] = Config.Load().Paused };
        return o;
    }

    public static string Describe(object? st)
    {
        var lines = new List<string>();
        var link = Py.Get(st, "link");
        if (link is null)
        {
            lines.Add($"game: {Py.Str(Py.Get(st, "link_error", "not connected"))}");
        }
        else
        {
            var f = Py.Get(link, "features");
            lines.Add("in game: " + (Py.Truthy(f)
                ? $"holo {(Py.Truthy(Py.Get(f, "holo")) ? "on" : "OFF")}, HUD {(Py.Truthy(Py.Get(f, "hud")) ? "on" : "OFF")}"
                : "holo and HUD on (this plugin build has no switches yet)"));
            var pace = Py.Or(Py.Get(link, "pace"), new JsonDict());
            foreach (var (key, name) in new[] { ("frame", "game frames"), ("tick", "world ticks") })
            {
                if (Py.Get(pace, key) is not { } p || !Py.Truthy(p)) continue;
                lines.Add($"  {name,-12} {Py.F(Py.Item(p, "per_second"), 6, 1)}/s  avg {Py.F(Py.Item(p, "avg_ms"), 6, 2)} ms  worst {Py.F(Py.Item(p, "max_ms"), 6, 1)} ms"
                          + $"  hitches >50 ms {Py.Str(Py.Item(p, "over50_ms"))}, >100 ms {Py.Str(Py.Item(p, "over100_ms"))}");
            }
            var perf = Py.Or(Py.Get(link, "perf"), new JsonDict());
            var (tick, hud, holo) = (Py.Get(perf, "tick"), Py.Get(perf, "hud.frame"), Py.Get(perf, "holo.frame"));
            var cost = new List<string>();
            if (Py.Truthy(tick)) cost.Add($"per tick avg {Py.F(Py.Item(tick, "avg_ms"), 3)} ms, worst {Py.F(Py.Item(tick, "max_ms"), 1)} ms");
            if (Py.Truthy(hud)) cost.Add($"HUD per frame {Py.F(Py.Item(hud, "avg_ms"), 3)} ms");
            if (Py.Truthy(holo)) cost.Add($"hologram per frame {Py.F(Py.Item(holo, "avg_ms"), 3)} ms, worst {Py.F(Py.Item(holo, "max_ms"), 1)} ms");
            if (cost.Count > 0) lines.Add("  Vesper's own work (last 10 s): " + string.Join("; ", cost));
            if (Py.Get(link, "gc") is { } gc && Py.Truthy(gc))
            {
                var n = Add(Add(Py.Item(gc, "gen0"), Py.Item(gc, "gen1")), Py.Item(gc, "gen2"));
                lines.Add($"  game memory clean-ups (.NET GC, last 10 s): {Py.Str(n)} ({Py.Str(Py.Item(gc, "gen2"))} full), {Py.Str(Py.Item(gc, "pause_ms"))} ms "
                          + $"paused in all; the latest one paused the game {Py.Str(Py.Item(gc, "max_pause_ms"))} ms");
            }
        }
        var comp = Py.Or(Py.Get(st, "companion"), new JsonDict());
        if (Py.Truthy(Py.Get(comp, "pid")))
        {
            var cpu = Py.Get(comp, "cpu_percent") is { } c ? $", {Py.F(c)}% of one core" : "";
            lines.Add($"companion: {(Py.Truthy(Py.Get(comp, "paused")) ? "OFF (paused)" : "on")}{cpu}");
        }
        else
        {
            lines.Add("companion: not running" + (Py.Truthy(Py.Get(comp, "paused")) ? " (set to off for when it starts)" : ""));
        }
        return string.Join("\n", lines);
    }

    // Python's + on JSON numbers: ints stay ints
    static object? Add(object? a, object? b) => a is long x && b is long y ? (object)(x + y) : Py.AsDouble(a) + Py.AsDouble(b);

    static void Perf(ArgValues a, Cli cli)
    {
        var parts = a.Strs("parts").Select(p => p.ToLowerInvariant()).ToList();
        if (parts.FirstOrDefault(p => !Parts.Contains(p) && p != "all") is { } bad)
            throw new SystemExitError($"unknown part {PyJson.ReprString(bad)}: one of {string.Join(", ", Parts)}, all");
        if (parts.Contains("all")) parts = [];
        var problems = new List<string>();
        var state = a.Str("state");
        if (state is "on" or "off")
        {
            problems = Switch(state == "on", parts, (m, p) =>
            {
                using var c = cli.NewLink();
                return c.Call(m, p.Select(x => new KeyValuePair<string, object?>(x.Item1, x.Item2)), TimeSpan.FromSeconds(4));
            });
            if (!a.Flag("watch")) Thread.Sleep(600); // the companion picks the change up within half a second
        }
        if (a.Flag("watch"))
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                Environment.Exit(0); // Ctrl+C stops watching, exit code 0 like Python's KeyboardInterrupt handler
            };
            cli.Print("every 10 s, Ctrl+C to stop; switch parts in game with /off and /on (chat key)");
            var every = a.Float("every") ?? 10;
            while (true)
            {
                var s = Status(cli);
                cli.Print(DateTime.Now.ToString("HH:mm:ss ") + Describe(s).Replace("\n", "\n         "));
                Thread.Sleep(TimeSpan.FromSeconds(Math.Max(0.0, every - 1)));
            }
        }
        var st = Status(cli);
        st["problems"] = Py.List(problems);
        cli.Emit(st, Describe(st) + string.Concat(problems.Select(p => $"\n! {p}")));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
}
