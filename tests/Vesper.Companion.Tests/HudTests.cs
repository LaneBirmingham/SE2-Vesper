using System.Text.Json.Nodes;
using Vesper.Companion.Hud;

namespace Vesper.Companion.Tests;

public class HudTests
{
    static readonly string Ellipsis = char.ConvertFromUtf32(0x2026);
    static readonly string Cursor = char.ConvertFromUtf32(0x258C);

    [Fact]
    public void Hud_payload()
    {
        var s = new HudState
        {
            Mode = "idle", Reply = string.Concat(Enumerable.Repeat("x ", 400)),
            JobsFn = () => [(JsonObject)JsonNode.Parse("""{"id": 1, "label": "Orbit Plan", "state": "running", "activity": "vesper mission check", "elapsed": 4}""")!],
        };
        var p = s.Payload();
        Assert.True((bool)p["visible"]!);
        Assert.False((bool)p["expanded"]!);
        Assert.StartsWith(Ellipsis, (string)p["reply"]!);
        Assert.True(((string)p["reply"]!).Length <= 381);
        Assert.Equal("Orbit Plan", (string)p["jobs"]![0]!["label"]!);
        s.Pinned = true;
        Assert.True((bool)s.Payload()["expanded"]!);
        Assert.Equal("short", HudState.TailAtWord("short", 10));
    }

    [Fact]
    public void Hud_full_text_keeps_the_newest_lines()
    {
        var s = new HudState();
        Assert.False(s.Payload().ContainsKey("transcript"));
        s.Transcript.Add(new TranscriptLine("you", new string('a', 10)));
        s.Transcript.Add(new TranscriptLine("vesper", new string('b', 50)));
        s.Full = true;
        var p = s.Payload();
        Assert.True((bool)p["full"]! && (bool)p["expanded"]!);
        Assert.Equal("""[{"who": "you", "text": "aaaaaaaaaa"}, {"who": "vesper", "text": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}]""",
            PyJson.Dumps(p["transcript"]));
        // a reply still streaming in shows as the last line
        s.Mode = "speaking";
        s.Reply = "partial answer";
        Assert.Equal("""{"who": "vesper", "text": "partial answer"}""", PyJson.Dumps(s.Payload()["transcript"]!.AsArray()[^1]));
        var cut = HudState.Fit([new TranscriptLine("you", new string('x', 30)), new TranscriptLine("vesper", new string('y', 20))], 25);
        Assert.Equal(["you", "vesper"], cut.Select(e => e.Who));
        Assert.Equal(Ellipsis + "xxxxx", cut[0].Text);
    }

    [Fact]
    public void Hud_shows_the_line_being_typed()
    {
        var s = new HudState { ChatKey = "SCROLLLOCK", Heard = "earlier words" };
        Assert.Contains("SCROLLLOCK type", (string)s.Payload()["hint"]!);
        s.Typed = "orbit the";
        var p = s.Payload();
        Assert.Equal("typing", (string)p["mode"]!);
        Assert.True((bool)p["expanded"]!);
        Assert.Equal("orbit the" + Cursor, (string)p["heard"]!);
        Assert.StartsWith("typing to Vesper", (string)p["hint"]!);
        Assert.Contains("Esc cancel", (string)p["hint"]!);
        s.Mode = "speaking"; // she keeps talking while you type
        Assert.Equal("speaking", (string)s.Payload()["mode"]!);
        Assert.Equal("orbit the" + Cursor, (string)s.Payload()["heard"]!);
        s.Typed = null;
        Assert.Equal("earlier words", (string)s.Payload()["heard"]!);
    }

    [Fact]
    public async Task Hud_sends_one_hidden_state_when_paused()
    {
        var link = new FakeLink((_, _) => null);
        var h = new HudLink(new HudState { Reply = "hi" }, link);
        await h.SendAsync();
        h.Paused = true;
        await h.SendAsync();
        await h.SendAsync();
        h.Paused = false;
        await h.SendAsync();
        Assert.Equal([true, false, true], link.Calls.Select(c => (bool)c.Args["state"]!["visible"]!)); // paused: down once, then quiet
        Assert.All(link.Calls, c => Assert.Equal("hud.set", c.Method));
    }

    [Fact]
    public async Task Hud_link_keeps_sending_and_says_goodbye()
    {
        var link = new FakeLink((_, _) => null);
        var h = new HudLink(new HudState(), link);
        h.Start();
        h.Touch(5);
        Assert.True(await TestEnv.Eventually(() => link.Calls.Count >= 1));
        Assert.True(h.Connected);
        await h.StopAsync();
        Assert.False((bool)link.Calls[^1].Args["state"]!["visible"]!); // the HUD comes down when she stops
    }

    [Fact]
    public async Task A_game_that_is_not_there_never_holds_the_hud_up()
    {
        var h = new HudLink(new HudState(), new FakeLink()); // not connected: every call throws
        h.Start();
        h.Touch();
        Assert.True(await TestEnv.Eventually(() => h.Error.Length > 0));
        Assert.False(h.Connected);
        var stop = h.StopAsync();
        Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(5000)));
    }
}
