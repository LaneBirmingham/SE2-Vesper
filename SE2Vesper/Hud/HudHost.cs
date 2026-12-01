using System.Text.Json;
using SE2Vesper.Link;

namespace SE2Vesper.Hud;

/// <summary>One line of the conversation on the full-text panel: who (you | vesper | job) and what.</summary>
public sealed record HudLine(string Who, string Text);

/// <summary>One background job as the HUD lists it.</summary>
public sealed record HudJob(int Id, string Label, string State, string Activity, double Elapsed);

/// <summary>
/// What the companion (<c>vesper companion run</c>) wants on screen: Vesper's state, the last exchange and the
/// background jobs. The companion owns all of it and sends the whole state with <c>hud.set</c> on every change (and
/// once a second as a heartbeat); the plugin only draws.
/// </summary>
public sealed record HudModel
{
    public bool Visible { get; init; }
    /// <summary>Full panel (talking, a fresh reply, a job change, pinned); otherwise just the small indicator.</summary>
    public bool Expanded { get; init; }
    /// <summary>idle | listening | transcribing | thinking | speaking</summary>
    public string Mode { get; init; } = "idle";
    public string Heard { get; init; } = "";
    public string Reply { get; init; } = "";
    public string Note { get; init; } = "";
    public double Level { get; init; }
    public IReadOnlyList<HudJob> Jobs { get; init; } = [];
    public string Hint { get; init; } = "";
    /// <summary>The full-text panel over the screen (the companion's read key), with the conversation so far.</summary>
    public bool Full { get; init; }
    public IReadOnlyList<HudLine> Transcript { get; init; } = [];

    /// <summary>Most text the full-text panel takes; the companion sends about this much, newest last.</summary>
    public const int TranscriptChars = 8000;

    public static readonly HudModel Hidden = new();

    /// <summary>Same picture as <paramref name="o"/> apart from the microphone level (lists compared by content).</summary>
    public bool SameAs(HudModel o) =>
        this with { Level = 0, Jobs = [], Transcript = [] } == o with { Level = 0, Jobs = [], Transcript = [] }
        && Jobs.SequenceEqual(o.Jobs) && Transcript.SequenceEqual(o.Transcript);

    public static HudModel Parse(JsonElement e)
    {
        string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        double D(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        bool B(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
        var jobs = new List<HudJob>();
        if (e.TryGetProperty("jobs", out var js) && js.ValueKind == JsonValueKind.Array)
        {
            foreach (var j in js.EnumerateArray().Take(8))
            {
                string JS(string n) => j.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                jobs.Add(new HudJob(
                    j.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt32() : 0,
                    Clip(JS("label"), 48), JS("state"), Clip(JS("activity"), 64),
                    j.TryGetProperty("elapsed", out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : 0));
            }
        }
        var lines = new List<HudLine>();
        int budget = TranscriptChars;
        if (e.TryGetProperty("transcript", out var ts) && ts.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in ts.EnumerateArray().Reverse().Take(40))
            {
                string TS(string n) => t.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                string text = TS("text");
                if (budget <= 0 || text.Length == 0)
                    continue;
                if (text.Length > budget)
                    text = "…" + text[^budget..];
                budget -= text.Length;
                lines.Add(new HudLine(Clip(TS("who"), 12), text));
            }
            lines.Reverse();
        }
        return new HudModel
        {
            Visible = B("visible"),
            Expanded = B("expanded"),
            Mode = S("mode") is { Length: > 0 } m ? m : "idle",
            Heard = Clip(S("heard"), 400),
            Reply = Clip(S("reply"), 800),
            Note = Clip(S("note"), 160),
            Level = System.Math.Clamp(D("level"), 0, 1),
            Jobs = jobs,
            Hint = Clip(S("hint"), 90),
            Full = B("full"),
            Transcript = lines,
        };
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n];
}

/// <summary>Holds the HUD between the pipe (any thread) and the renderer (the client's frame).</summary>
public sealed class HudHost
{
    /// <summary>Without a heartbeat for this long the companion is gone: the HUD comes down.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromSeconds(6);

    private volatile HudModel _model = HudModel.Hidden;
    private long _updatedTicks;
    private long _sets;
    private volatile string _render = "not drawing yet";

    public long Sets => Interlocked.Read(ref _sets);

    /// <summary>Switched off (link.features): nothing is drawn, whatever the companion sends.</summary>
    public volatile bool Off;

    /// <summary>The HUD to draw now: hidden when the companion stopped sending.</summary>
    public HudModel Current(DateTime utcNow)
    {
        var m = _model;
        if (!m.Visible || Off)
            return HudModel.Hidden;
        return utcNow - new DateTime(Interlocked.Read(ref _updatedTicks), DateTimeKind.Utc) > Stale ? HudModel.Hidden : m;
    }

    public object Set(Params p, DateTime utcNow)
    {
        var raw = p.Raw("state") ?? throw new LinkException("missing param \"state\"");
        if (raw.ValueKind != JsonValueKind.Object)
            throw new LinkException("param \"state\" must be an object");
        _model = HudModel.Parse(raw);
        Interlocked.Exchange(ref _updatedTicks, utcNow.Ticks);
        Interlocked.Increment(ref _sets);
        return new { ok = true, render = _render };
    }

    public void ReportRender(string state) => _render = state;

    public object Status(DateTime utcNow) => new
    {
        visible = Current(utcNow).Visible,
        model = _model,
        sets = Sets,
        last_update_s = _updatedTicks == 0 ? (double?)null : (utcNow - new DateTime(Interlocked.Read(ref _updatedTicks), DateTimeKind.Utc)).TotalSeconds,
        render = _render,
    };
}
