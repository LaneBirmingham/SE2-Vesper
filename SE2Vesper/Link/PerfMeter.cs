using System.Diagnostics;

namespace SE2Vesper.Link;

/// <summary>
/// How long the plugin's own work takes per tick or frame, by section (link requests, missions, hologram, HUD...), to
/// find what makes the game stutter. Keeps the current and the last complete window of <see cref="WindowSeconds"/>:
/// calls, average, worst and the number of spikes over 2 and 8 ms. Any thread may record.
/// </summary>
public sealed class PerfMeter
{
    public const double WindowSeconds = 10;

    private sealed class Section
    {
        public long Count;
        public double Total, Max;
        public int Over2, Over8;
        public Window? Last;
    }

    public sealed record Window(long Count, double AvgMs, double MaxMs, int Over2Ms, int Over8Ms);

    private readonly Dictionary<string, Section> _sections = [];
    private readonly Lock _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _windowStart;

    public static PerfMeter Shared { get; } = new();

    public void Record(string section, double ms)
    {
        lock (_lock)
        {
            Roll();
            if (!_sections.TryGetValue(section, out var s))
                _sections[section] = s = new Section();
            s.Count++;
            s.Total += ms;
            if (ms > s.Max)
                s.Max = ms;
            if (ms > 2)
                s.Over2++;
            if (ms > 8)
                s.Over8++;
        }
    }

    /// <summary>
    /// The game's own pace, beat by beat (<c>frame</c> from the UI's per-frame update, <c>tick</c> from the world tick):
    /// how many per second, the average and the longest gap, and the hitches (gaps over 50 and 100 ms). Gaps of a
    /// second or more are pauses (menus, loading, Alt+Tab), not hitches: skipped.
    /// </summary>
    public sealed record Pace(long Beats, double PerSecond, double AvgMs, double MaxMs, int Over50Ms, int Over100Ms);

    private sealed class Beats
    {
        public long Last, Count;
        public double Total, Max;
        public int Over50, Over100;
        public Pace? Done;
    }

    private readonly Dictionary<string, Beats> _beats = [];

    /// <summary>One beat of <paramref name="section"/> (a frame, a tick): records the gap since the last one.</summary>
    public void Beat(string section) => BeatAt(section, Stopwatch.GetTimestamp());

    internal void BeatAt(string section, long timestamp)
    {
        lock (_lock)
        {
            Roll();
            if (!_beats.TryGetValue(section, out var b))
            {
                _beats[section] = new Beats { Last = timestamp };
                return;
            }
            double ms = Stopwatch.GetElapsedTime(b.Last, timestamp).TotalMilliseconds;
            b.Last = timestamp;
            if (ms >= 1000 || ms < 0)
                return;
            b.Count++;
            b.Total += ms;
            if (ms > b.Max)
                b.Max = ms;
            if (ms > 50)
                b.Over50++;
            if (ms > 100)
                b.Over100++;
        }
    }

    private static Pace PaceOf(Beats b) => new(b.Count, b.Total > 0 ? System.Math.Round(b.Count * 1000 / b.Total, 1) : 0,
        b.Count > 0 ? System.Math.Round(b.Total / b.Count, 2) : 0, System.Math.Round(b.Max, 1), b.Over50, b.Over100);

    /// <summary>The last complete window of each beat (the current one while the first is still filling).</summary>
    public IReadOnlyDictionary<string, Pace> PaceSnapshot()
    {
        lock (_lock)
        {
            Roll();
            return _beats.ToDictionary(kv => kv.Key, kv => kv.Value.Done ?? PaceOf(kv.Value));
        }
    }

    /// <summary>Times the scope: <c>using (perf.Time("holo")) { ... }</c>.</summary>
    public Scope Time(string section) => new(this, section);

    public readonly struct Scope(PerfMeter meter, string section) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();

        public void Dispose() => meter.Record(section, Stopwatch.GetElapsedTime(_start).TotalMilliseconds);
    }

    /// <summary>The process's garbage collections in the last window: a long pause freezes every thread of the game.</summary>
    public sealed record GcWindow(int Gen0, int Gen1, int Gen2, double PauseMs, double MaxPauseMs);

    private (int G0, int G1, int G2, TimeSpan Pause) _gcStart = Gc();
    private GcWindow? _gcLast;

    private static (int, int, int, TimeSpan) Gc() =>
        (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration());

    public GcWindow? LastGc
    {
        get
        {
            lock (_lock)
            {
                Roll();
                return _gcLast;
            }
        }
    }

    private void Roll()
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (now - _windowStart < WindowSeconds)
            return;
        var g = Gc();
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        _gcLast = new GcWindow(g.Item1 - _gcStart.G0, g.Item2 - _gcStart.G1, g.Item3 - _gcStart.G2,
            System.Math.Round((g.Item4 - _gcStart.Pause).TotalMilliseconds, 1),
            System.Math.Round(info.PauseDurations.Length > 0 ? info.PauseDurations[0].TotalMilliseconds : 0, 1));
        _gcStart = g;
        foreach (var s in _sections.Values)
        {
            s.Last = new Window(s.Count, s.Count > 0 ? System.Math.Round(s.Total / s.Count, 3) : 0, System.Math.Round(s.Max, 2), s.Over2, s.Over8);
            s.Count = 0;
            s.Total = s.Max = 0;
            s.Over2 = s.Over8 = 0;
        }
        foreach (var b in _beats.Values)
        {
            b.Done = PaceOf(b);
            b.Count = 0;
            b.Total = b.Max = 0;
            b.Over50 = b.Over100 = 0;
        }
        _windowStart = now;
    }

    /// <summary>The last complete window per section (the current one while the first is still filling).</summary>
    public IReadOnlyDictionary<string, Window> Snapshot()
    {
        lock (_lock)
        {
            Roll();
            return _sections.ToDictionary(kv => kv.Key, kv => kv.Value.Last ?? new Window(kv.Value.Count,
                kv.Value.Count > 0 ? System.Math.Round(kv.Value.Total / kv.Value.Count, 3) : 0, System.Math.Round(kv.Value.Max, 2),
                kv.Value.Over2, kv.Value.Over8));
        }
    }
}
