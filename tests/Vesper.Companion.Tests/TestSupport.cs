using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Vesper.Companion.Jobs;
using Vesper.Companion.Link;
using Vesper.Companion.Speech;

namespace Vesper.Companion.Tests;

/// <summary>A data dir of its own for one test (never the player's ~/.se2-vesper).</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vesper-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                Directory.Delete(Path, true);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(100); // a child process still holds a file
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }
}

/// <summary>Vesper Link answered from a table (or a function); every call is kept.</summary>
public sealed class FakeLink(Func<string, JsonObject, JsonNode?>? answer = null) : ILink
{
    public List<(string Method, JsonObject Args)> Calls { get; } = [];

    public Task<JsonNode?> CallAsync(string method, JsonObject? args = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var a = (JsonObject?)args?.DeepClone() ?? [];
        lock (Calls) Calls.Add((method, a));
        if (answer is null) throw new LinkNotConnectedException("Vesper Link is not running");
        return Task.FromResult(answer(method, a)?.DeepClone());
    }

    public static FakeLink From(Dictionary<string, string> json) =>
        new((m, _) => json.TryGetValue(m, out var j) ? JsonNode.Parse(j) : throw new LinkException($"unknown method \"{m}\""));
}

public sealed class FakeSpeaker : ISpeaker
{
    public List<string> Said { get; } = [];
    public List<string> Rates { get; } = [];
    public int Stops { get; private set; }
    public string Voice { get; set; } = "af_heart";
    public bool Busy { get; set; }
    public float Volume { get; set; } = 1;
    public bool Disposed { get; private set; }
    public event Action<bool>? SpeakingChanged;

    public void SetRate(string rate) => Rates.Add(rate);
    public void Say(string text) => Said.Add(text);
    public void Stop() => Stops++;
    public void Dispose() => Disposed = true;
    public void Speaking(bool on) => SpeakingChanged?.Invoke(on);
}

public sealed class MemoryCredentials : ICredentialStore
{
    public Dictionary<string, string> Entries { get; } = [];
    public string? Get(string user) => Entries.GetValueOrDefault(user);
    public void Set(string user, string secret) => Entries[user] = secret;
    public bool Delete(string user) => Entries.Remove(user);
}

/// <summary>An HTTP endpoint answered in the test (Python's httpx.MockTransport).</summary>
public sealed class StubHandler(Func<JsonObject, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<JsonObject> Bodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
        Bodies.Add(body);
        return answer(body);
    }

    /// <summary>Server-sent events: one chunk per delta, then [DONE].</summary>
    public static HttpResponseMessage Sse(params JsonObject[] deltas)
    {
        var sb = new StringBuilder();
        foreach (var d in deltas)
            sb.Append("data: ").Append(new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = d }) }.ToJsonString()).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    public static HttpResponseMessage Error(int status, string json) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public static class TestEnv
{
    /// <summary>How to run the fake Claude Code (tests/FakeClaude, copied beside the tests).</summary>
    public static IReadOnlyList<string> FakeClaude
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "fake-claude");
            var exe = Path.Combine(dir, OperatingSystem.IsWindows() ? "FakeClaude.exe" : "FakeClaude");
            return File.Exists(exe) ? [exe] : ["dotnet", Path.Combine(dir, "FakeClaude.dll")];
        }
    }

    /// <summary>A companion on a temp data dir, not started (tests drive her directly).</summary>
    public static Companion NewCompanion(TempDir dir, ILink? link = null, Config? cfg = null, Action<string, string>? log = null) =>
        new(new CompanionOptions
        {
            Config = cfg ?? new Config(),
            Link = link ?? new FakeLink(),
            DataDir = dir.Path,
            Jobs = new JobCli(dir.Path),
            Credentials = new MemoryCredentials(),
            UseKeys = false,
            Log = log,
        });

    public static Func<CancellationToken, Task<string>> Snapshot(string s) => _ => Task.FromResult(s);

    /// <summary>Polls until <paramref name="ok"/> or the timeout.</summary>
    public static async Task<bool> Eventually(Func<bool> ok, double seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (ok()) return true;
            await Task.Delay(25);
        }
        return ok();
    }
}
