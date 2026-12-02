using System.Text.Json.Nodes;

namespace Vesper.Companion.Hosting;

/// <summary>One line of the conversation (or a system line) as the settings page shows it.</summary>
/// <param name="Seq">Its place in the feed (1, 2, ...): the page asks for the lines after the last one it has.</param>
/// <param name="T">When it was said (Unix seconds).</param>
/// <param name="Who">you, vesper, job, tool, system or error.</param>
internal sealed record FeedLine(long Seq, double T, string Who, string Text)
{
    public JsonObject ToJson() => new() { ["seq"] = Seq, ["t"] = Py.Round(T, 3), ["who"] = Who, ["text"] = Text };
}

/// <summary>
/// The conversation for the settings page: the last lines from her log when the host starts, then every line she
/// says as she says it. Written on her thread, read by the page's requests (a long poll waits here for the next line).
/// It outlives a restart of her, so the page keeps the whole conversation.
/// </summary>
internal sealed class ConversationFeed
{
    public const int Keep = 400;

    readonly object _gate = new();
    readonly List<FeedLine> _lines = [];
    long _seq;
    TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long Last
    {
        get
        {
            lock (_gate) return _seq;
        }
    }

    public void Add(string who, string text, double? t = null)
    {
        TaskCompletionSource wake;
        lock (_gate)
        {
            _lines.Add(new FeedLine(++_seq, t ?? Py.Now(), who, text));
            if (_lines.Count > Keep) _lines.RemoveRange(0, _lines.Count - Keep);
            wake = _next;
            _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        wake.TrySetResult();
    }

    /// <summary>The last lines of her log (once, before anything else is in the feed).</summary>
    public void Preload(string logFile, int n = 80)
    {
        lock (_gate)
        {
            if (_seq > 0) return;
        }
        List<JsonObject> recent;
        try
        {
            recent = CompanionFiles.RecentLines(logFile, n, showSystem: true).Lines;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var e in recent)
        {
            var who = e["who"] is JsonValue w && w.TryGetValue<string>(out var s) ? s : "system";
            var t = e["t"] is JsonValue tv && tv.TryGetValue<double>(out var d) ? d : (double?)null;
            Add(who, Py.Str(e["text"]), t);
        }
    }

    /// <summary>The lines after <paramref name="after"/>, and the number to ask after next time.</summary>
    public (List<FeedLine> Lines, long Next) After(long after)
    {
        lock (_gate)
        {
            if (after > _seq) after = 0; // a page from before a restart of the game: start over
            return (_lines.Where(l => l.Seq > after).ToList(), _seq);
        }
    }

    /// <summary>Like <see cref="After"/>, but waits up to <paramref name="wait"/> for a new line when there is none.</summary>
    public async Task<(List<FeedLine> Lines, long Next)> WaitAsync(long after, TimeSpan wait, CancellationToken ct)
    {
        Task next;
        lock (_gate)
        {
            if (after > _seq || _seq > after) return After(after);
            next = _next.Task;
        }
        try
        {
            await next.WaitAsync(wait, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            // nothing new: the page asks again
        }
        return After(after);
    }
}
