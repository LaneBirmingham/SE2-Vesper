using System.Text.Json.Nodes;

namespace Vesper.Companion.Hud;

/// <summary>One line of the conversation on the full-text panel.</summary>
/// <param name="Who">you | vesper | job</param>
public sealed record TranscriptLine(string Who, string Text);

/// <summary>
/// What the in-game HUD shows (Python: <c>hud.HudState</c>). The plugin only draws: the state lives here and goes
/// out whole with <c>hud.set</c>. <c>expanded</c> follows push-to-talk, replies, job changes and the pin key, and
/// falls back to a small indicator <c>hud_linger_s</c> after the last activity. Touched only on her loop thread.
/// </summary>
public sealed class HudState
{
    public const int TranscriptChars = 6000; // under the plugin's HudModel.TranscriptChars; older lines drop off the top
    public const int TranscriptKeep = 30;

    public string Mode { get; set; } = "idle"; // idle | listening | transcribing | thinking | speaking | offline
    public string Heard { get; set; } = ""; // what the player said last
    public string Reply { get; set; } = ""; // what Vesper said last (streams in)
    public string Note { get; set; } = ""; // a line under the reply: a tool in use, an error
    public double Level { get; set; } // microphone level 0..1 while listening
    public List<JsonObject> Jobs { get; set; } = [];
    public bool Pinned { get; set; }
    public bool Full { get; set; } // the whole conversation over the screen (the read key)
    public List<TranscriptLine> Transcript { get; } = []; // oldest first
    public double ActiveUntil { get; set; }
    public string PttKey { get; set; } = "F3";
    public string ReadKey { get; set; } = "HOME";
    public string SkipKey { get; set; } = "END";
    public string ChatKey { get; set; } = "SCROLLLOCK";
    public string? Typed { get; set; } // the line being typed to her (the chat key), null when closed
    public Func<List<JsonObject>>? JobsFn { get; set; } // the live job list (elapsed keeps counting)

    public JsonObject Payload(double? now = null)
    {
        var t = now ?? Py.Now();
        var expanded = Full || Pinned || Mode != "idle" || t < ActiveUntil;
        var typing = Typed is not null;
        var jobs = JobsFn?.Invoke() ?? Jobs;
        var o = new JsonObject
        {
            ["visible"] = true,
            ["expanded"] = expanded || typing,
            ["mode"] = typing && Mode == "idle" ? "typing" : Mode,
            ["heard"] = typing ? Py.Tail(Typed!, 299) + "\u258C" : Py.Tail(Heard, 300),
            ["reply"] = TailAtWord(Reply, 380),
            ["note"] = Py.Head(Note, 120),
            ["level"] = Py.Round(Math.Min(1.0, Level), 3),
            ["jobs"] = new JsonArray(jobs.Skip(Math.Max(0, jobs.Count - 5)).Select(j => (JsonNode?)new JsonObject
            {
                ["id"] = j["id"]?.DeepClone(),
                ["label"] = j["label"]?.DeepClone(),
                ["state"] = j["state"]?.DeepClone(),
                ["activity"] = Py.Head(Py.Str(j["activity"]), 60),
                ["elapsed"] = j["elapsed"]?.DeepClone(),
            }).ToArray()),
            ["hint"] = typing
                ? "typing to Vesper  \u00B7  Enter send  \u00B7  Esc cancel  \u00B7  Ctrl+V paste"
                : $"hold {PttKey} to talk  \u00B7  {ChatKey} type  \u00B7  {ReadKey} full text  \u00B7  {SkipKey} skip",
            ["time"] = Py.Round(t, 2),
        };
        if (Full)
        {
            IReadOnlyList<TranscriptLine> entries = Transcript;
            if (Reply.Length > 0 && Mode is "thinking" or "speaking"
                && (entries.Count == 0 || entries[^1] != new TranscriptLine("vesper", Reply)))
                entries = [.. entries, new TranscriptLine("vesper", Reply)]; // still streaming in
            o["full"] = true;
            o["transcript"] = new JsonArray(Fit(entries, TranscriptChars)
                .Select(e => (JsonNode?)new JsonObject { ["who"] = e.Who, ["text"] = e.Text }).ToArray());
        }
        return o;
    }

    /// <summary>The newest entries whose text fits in <paramref name="budget"/> characters (the oldest one kept is
    /// cut at its start).</summary>
    public static List<TranscriptLine> Fit(IReadOnlyList<TranscriptLine> entries, int budget)
    {
        var o = new List<TranscriptLine>();
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (budget <= 0) break;
            var e = entries[i];
            var text = Py.Len(e.Text) <= budget ? e.Text : "\u2026" + Py.Tail(e.Text, budget);
            o.Add(new TranscriptLine(e.Who, text));
            budget -= Py.Len(text);
        }
        o.Reverse();
        return o;
    }

    /// <summary>The end of a long reply (the part being spoken), cut at a word.</summary>
    public static string TailAtWord(string text, int n)
    {
        if (Py.Len(text) <= n) return text;
        var cut = Py.Tail(text, n);
        var sp = cut.IndexOf(' ');
        return "\u2026" + (sp >= 0 ? cut[(sp + 1)..] : cut);
    }
}
