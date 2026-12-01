using System.Text.Json;
using SE2Vesper.Hud;
using SE2Vesper.Link;

namespace SE2Vesper.Tests;

public class HudTests
{
    private static Params P(string json) => new(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Hud_state_from_the_companion_is_drawn_until_it_goes_quiet()
    {
        var hud = new HudHost();
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(hud.Current(t0).Visible);
        hud.Set(P("""
            {"state": {"visible": true, "expanded": true, "mode": "thinking", "heard": "orbit the rock", "reply": "On it.",
             "level": 3, "jobs": [{"id": 2, "label": "Orbit Plan", "state": "running", "activity": "vesper mission check", "elapsed": 12}]}}
            """), t0);
        var m = hud.Current(t0.AddSeconds(1));
        Assert.True(m.Visible);
        Assert.Equal("thinking", m.Mode);
        Assert.Equal(1, m.Level); // clamped
        Assert.Equal("Orbit Plan", Assert.Single(m.Jobs).Label);
        Assert.False(hud.Current(t0 + HudHost.Stale + TimeSpan.FromSeconds(1)).Visible); // the companion stopped
        hud.Set(P("""{"state": {"visible": false}}"""), t0);
        Assert.False(hud.Current(t0).Visible);
        Assert.Throws<LinkException>(() => hud.Set(P("""{"state": 3}"""), t0));
    }

    [Fact]
    public void Same_state_compares_equal_so_the_view_skips_relayout()
    {
        var a = HudModel.Parse(JsonDocument.Parse("""{"visible": true, "mode": "idle", "reply": "hi"}""").RootElement);
        var b = HudModel.Parse(JsonDocument.Parse("""{"visible": true, "mode": "idle", "reply": "hi"}""").RootElement);
        Assert.True(a.SameAs(b));
        Assert.False(a.SameAs(b with { Level = 0.5, Mode = "speaking" }));
    }

    [Fact]
    public void Full_text_keeps_the_newest_lines_within_the_budget()
    {
        string big = new('x', HudModel.TranscriptChars - 10);
        var m = HudModel.Parse(JsonDocument.Parse($$"""
            {"visible": true, "full": true, "transcript": [
              {"who": "you", "text": "dropped"}, {"who": "job", "text": "{{big}}"}, {"who": "vesper", "text": "newest line"}]}
            """).RootElement);
        Assert.True(m.Full);
        Assert.Equal(["job", "vesper"], m.Transcript.Select(l => l.Who));
        Assert.Equal("newest line", m.Transcript[^1].Text);
        Assert.StartsWith("…", m.Transcript[0].Text);
        var same = HudModel.Parse(JsonDocument.Parse($$"""
            {"visible": true, "full": true, "transcript": [
              {"who": "you", "text": "dropped"}, {"who": "job", "text": "{{big}}"}, {"who": "vesper", "text": "newest line"}]}
            """).RootElement);
        Assert.True(m.SameAs(same));
    }
}
