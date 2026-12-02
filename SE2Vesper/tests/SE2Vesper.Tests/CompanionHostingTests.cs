using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SE2Vesper.Hosting;
using SE2Vesper.Link;
using SE2Vesper.Tests.Sim;
using Vesper.Companion;
using Vesper.Companion.Hosting;
using Vesper.Companion.Settings;
using Vesper.Companion.Speech;
using CompanionLink = Vesper.Companion.Link;

namespace SE2Vesper.Tests;

/// <summary>
/// Vesper herself hosted the way the plugin hosts her: the in-process link, her start and stop, her switches and her
/// settings page. Never the player's data dir, credentials, microphone or speakers: temp folders and fakes.
/// </summary>
public class CompanionHostingTests
{
    private static JsonElement P(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>The game thread: ticks the link host as the game's world tick does.</summary>
    private sealed class GameThread : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Thread _thread;

        public GameThread(LinkHost host, SimGame game, Scenario sc)
        {
            _thread = new Thread(() =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    host.Tick(game);
                    sc.World.Step();
                    Thread.Sleep(1);
                }
            }) { IsBackground = true, Name = "test game thread" };
            _thread.Start();
        }

        public int Id => _thread.ManagedThreadId;

        public void Dispose()
        {
            _stop.Cancel();
            _thread.Join();
        }
    }

    [Fact]
    public async Task The_in_process_link_answers_as_the_pipe_does_and_never_on_the_game_thread()
    {
        var sc = new Scenario();
        var game = new SimGame(sc);
        using var host = new LinkHost("test", _ => { });
        using var pipe = new PipeServer("unused", host.Handle, _ => { });
        using var link = new InProcessLink(host.Handle);
        using var tick = new GameThread(host, game, sc);

        // a game method waits for the game thread's tick; she carries on elsewhere
        var grids = await link.CallAsync("grids.list", new JsonObject { ["limit"] = 5 }, TimeSpan.FromSeconds(4));
        Assert.NotEqual(tick.Id, Environment.CurrentManagedThreadId);
        var viaPipe = JsonNode.Parse(await pipe.Respond("""{"id": 1, "method": "grids.list", "params": {"limit": 5}}""", default))!;
        Assert.Equal(viaPipe["result"]!.ToJsonString(), grids!.ToJsonString());
        Assert.Equal("Scout", (string)grids["grids"]![0]!["name"]!);

        // answered at once, no game thread needed
        var ping = await link.CallAsync("link.ping");
        Assert.Equal("""{"pong":true,"version":"test"}""", ping!.ToJsonString());
        await link.CallAsync("hud.set", new JsonObject { ["state"] = new JsonObject { ["visible"] = true, ["reply"] = "Hello." } });
        Assert.Equal("Hello.", host.Hud.Current(DateTime.UtcNow).Reply);

        // the plugin's errors, word for word
        var unknown = await Assert.ThrowsAsync<CompanionLink.LinkException>(() => link.CallAsync("warp.drive"));
        var pipeError = JsonNode.Parse(await pipe.Respond("""{"id": 2, "method": "warp.drive"}""", default))!;
        Assert.Equal((string)pipeError["error"]!, unknown.Message);
        var nope = await Assert.ThrowsAsync<CompanionLink.LinkException>(() => link.CallAsync("grid.info", new JsonObject { ["grid"] = "Nope" }));
        Assert.Contains("Nope", nope.Message);
    }

    [Fact]
    public async Task The_in_process_link_times_out_and_goes_away_cleanly()
    {
        using var host = new LinkHost("test", _ => { });
        using var link = new InProcessLink(host.Handle);
        // no game tick (a main menu): her own timeout, not the link's 5 s
        var sw = Stopwatch.StartNew();
        var slow = await Assert.ThrowsAsync<CompanionLink.LinkException>(() => link.CallAsync("world.info", null, TimeSpan.FromSeconds(0.3)));
        Assert.Contains("did not answer within 0.3 s", slow.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3));

        var waiting = link.CallAsync("world.info", null, TimeSpan.FromSeconds(30));
        link.Dispose();
        await Assert.ThrowsAsync<CompanionLink.LinkNotConnectedException>(() => waiting);
        await Assert.ThrowsAsync<CompanionLink.LinkNotConnectedException>(() => link.CallAsync("link.ping"));
    }

    // ------------------------------------------------------------------ her whole start and stop

    /// <summary>Vesper Link answered from a table: the HUD and the status; anything else "the game is not simulating".</summary>
    private sealed class FakeLink : CompanionLink.ILink
    {
        public int HudSets;
        public JsonObject? LastHud;

        public Task<JsonNode?> CallAsync(string method, JsonObject? args = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            switch (method)
            {
                case "hud.set":
                    Interlocked.Increment(ref HudSets);
                    LastHud = (JsonObject?)args?["state"]?.DeepClone();
                    return Task.FromResult<JsonNode?>(null);
                case "link.status":
                    return Task.FromResult(JsonNode.Parse("""{"version": "test", "world_loaded": true, "world": "Test", "simulating": true}"""));
                default:
                    throw new CompanionLink.LinkException("the game is not simulating (main menu, loading screen or paused)");
            }
        }
    }

    /// <summary>Her voice without a sound card: what she says is only written down. No microphone.</summary>
    private sealed class FakeVoice : IVoiceFactory
    {
        public readonly FakeSpeaker Speaker = new();
        public IMicrophone OpenMicrophone(string device) => throw new ArgumentException("no microphone in tests");
        public IReadOnlyList<string> Microphones() => ["Test Mic"];
        public Task<ITranscriber> LoadTranscriberAsync(string path, IProgress<ModelProgress>? progress, CancellationToken ct) =>
            Task.FromException<ITranscriber>(new InvalidOperationException("no speech to text in tests"));
        public Task<ISpeaker> LoadSpeakerAsync(string voice, string rate, float volume, IProgress<ModelProgress>? progress, CancellationToken ct)
        {
            progress?.Report(new ModelProgress("voice", ModelStage.Download, 40, 100));
            progress?.Report(new ModelProgress("voice", ModelStage.Ready));
            return Task.FromResult<ISpeaker>(Speaker);
        }
        public IReadOnlyList<VoiceInfo> Voices() => [new("af_heart", "American English, female")];
        public bool TranscriberDownloaded => false;
        public bool VoiceDownloaded => true;
    }

    private sealed class FakeSpeaker : ISpeaker
    {
        public readonly List<string> Said = [];
        public volatile bool Disposed;
        public string Voice => "af_heart";
        public bool Busy => false;
        public float Volume { get; set; } = 1;
        public event Action<bool>? SpeakingChanged;
        public void SetRate(string rate) { }
        public void Say(string text)
        {
            lock (Said) Said.Add(text);
            SpeakingChanged?.Invoke(false);
        }
        public void Stop() { }
        public void Dispose() => Disposed = true;
    }

    /// <summary>An OpenAI-compatible chat endpoint on 127.0.0.1 that answers every turn the same.</summary>
    private sealed class FakeEndpoint : IDisposable
    {
        private readonly HttpListener _http = new();
        private readonly Task _loop;
        public readonly List<string> Bodies = [];

        public FakeEndpoint()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            Port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            _http.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _http.Start();
            _loop = Task.Run(async () =>
            {
                while (_http.IsListening)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await _http.GetContextAsync();
                    }
                    catch (Exception)
                    {
                        return;
                    }
                    string body;
                    using (var r = new StreamReader(ctx.Request.InputStream))
                        body = await r.ReadToEndAsync();
                    lock (Bodies) Bodies.Add(body);
                    var sse = "data: {\"choices\": [{\"delta\": {\"content\": \"Hello, Commander.\"}}]}\n\ndata: [DONE]\n\n";
                    var bytes = Encoding.UTF8.GetBytes(sse);
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
        }

        public int Port { get; }
        public string Base => $"http://127.0.0.1:{Port}/v1";

        public void Dispose()
        {
            _http.Stop();
            _http.Close();
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
    }

    private sealed class Dirs : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "vesper-hosting-tests", Guid.NewGuid().ToString("N")[..10]);
        public string Data => Path.Combine(Root, "home");
        public string Runtime => Path.Combine(Root, "runtime");
        public string Plugin => Path.Combine(Root, "plugin");

        public Dirs()
        {
            foreach (var d in new[] { Data, Runtime, Plugin })
                Directory.CreateDirectory(d);
        }

        public void Settings(string json) => File.WriteAllText(Path.Combine(Data, "companion.json"), json);

        public void Dispose()
        {
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    Directory.Delete(Root, true);
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }

    private static GameCompanion StartHer(Dirs d, CompanionLink.ILink link, List<string> log, IVoiceFactory? voice = null,
        List<string>? opened = null) =>
        GameCompanion.Start(new GameCompanion.Options
        {
            Link = link,
            PluginDir = d.Plugin,
            RuntimeDir = d.Runtime,
            DataDir = d.Data,
            Log = line => { lock (log) log.Add(line); },
            Version = "test",
            Voice = () => voice,
            UseKeys = false,
            Credentials = new MemoryKeys(),
            OpenUrl = url => { if (opened is not null) lock (opened) opened.Add(url); },
            FindClaude = _ => null,
            ClaudeSignedIn = (_, _) => Task.FromResult<bool?>(null),
            PagePort = 0,
        });

    private sealed class MemoryKeys : ICredentialStore
    {
        private readonly Dictionary<string, string> _e = [];
        public string? Get(string user) => _e.GetValueOrDefault(user);
        public void Set(string user, string secret) => _e[user] = secret;
        public bool Delete(string user) => _e.Remove(user);
    }

    private static async Task<bool> Eventually(Func<bool> ok, double seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (ok())
                return true;
            await Task.Delay(25);
        }
        return ok();
    }

    [Fact]
    public async Task She_starts_with_the_link_serves_her_page_talks_and_stops_with_nothing_left()
    {
        using var d = new Dirs();
        using var endpoint = new FakeEndpoint();
        d.Settings($$"""{"mode": "api", "api_base": "{{endpoint.Base}}", "api_model": "fake", "api_key_env": "", "voice": "af_heart"}""");
        var link = new FakeLink();
        var voice = new FakeVoice();
        var log = new List<string>();
        var opened = new List<string>();
        var children = ChildPids();

        var sw = Stopwatch.StartNew();
        var g = StartHer(d, link, log, voice, opened);
        Assert.True(sw.ElapsedMilliseconds < 200, "the plugin's pump is never held up"); // she comes up on the pool
        await g.Starting.WaitAsync(TimeSpan.FromSeconds(10));
        var host = g.Host!;
        Assert.Equal(CompanionHost.Running, host.State);
        Assert.Equal(Environment.ProcessId, JsonNode.Parse(File.ReadAllText(host.Paths.PidFile))!["pid"]!.GetValue<int>());
        Assert.True(await Eventually(() => link.HudSets > 0), "her HUD reaches the game");

        // the page, where `vesper companion window` and a double-click find it
        var url = host.PageUrl!;
        Assert.Equal(url, SettingsPageInfo.Read(host.Paths));
        var shortcut = Path.Combine(d.Runtime, "Vesper.url");
        Assert.Contains($"URL={url}", File.ReadAllText(shortcut));
        // the log says where, never the token: the game's log files get shared in bug reports
        var token = new Uri(url).AbsolutePath.Trim('/');
        lock (log)
        {
            Assert.Contains(log, l => l.StartsWith($"settings page on 127.0.0.1:{new Uri(url).Port} "));
            Assert.DoesNotContain(log, l => l.Contains(token));
        }
        using var http = new HttpClient();
        var page = await http.GetStringAsync(url);
        Assert.Contains("<h1>Vesper</h1>", page);

        // a line typed on the page reaches her chat, and her answer comes back to the page and her voice
        var origin = new Uri(url).GetLeftPart(UriPartial.Authority);
        using (var req = new HttpRequestMessage(HttpMethod.Post, url + "api/send") { Content = new StringContent("""{"text": "hello Vesper"}""", Encoding.UTF8) })
        {
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.Add("Origin", origin);
            using var res = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
        Assert.True(await Eventually(() => { lock (endpoint.Bodies) return endpoint.Bodies.Any(b => b.Contains("hello Vesper")); }));
        async Task<JsonArray> Feed() => JsonNode.Parse(await http.GetStringAsync(url + "api/feed?after=0"))!["lines"]!.AsArray();
        var heard = false;
        for (int i = 0; i < 200 && !heard; i++)
        {
            heard = (await Feed()).Any(l => (string)l!["who"]! == "vesper" && (string)l["text"]! == "Hello, Commander.");
            if (!heard)
                await Task.Delay(50);
        }
        Assert.True(heard, "her answer is on the page");
        Assert.True(await Eventually(() => { lock (voice.Speaker.Said) return voice.Speaker.Said.Contains("Hello, Commander."); }));
        var state = JsonNode.Parse(await http.GetStringAsync(url + "api/state"))!;
        Assert.Equal("fake at " + endpoint.Base, (string)state["vesper"]!["talks_through"]!);
        Assert.Equal("af_heart", (string)state["speech"]!["voice"]!);
        Assert.Equal("Test", (string)state["link"]!["world"]!);

        // her system lines go to the plugin log; the conversation does not
        lock (log)
        {
            Assert.Contains(log, l => l.Contains("companion system: talking through fake"));
            Assert.DoesNotContain(log, l => l.Contains("hello Vesper"));
        }

        // the plugin's Dispose: a bounded wait, and nothing of hers is left
        sw.Restart();
        g.Stop(TimeSpan.FromSeconds(5));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6));
        Assert.True(await Eventually(() => host.Leftovers().Count == 0), string.Join(", ", host.Leftovers()));
        Assert.True(voice.Speaker.Disposed);
        Assert.False((bool)link.LastHud!["visible"]!); // the HUD comes down with her
        Assert.False(File.Exists(host.Paths.PidFile));
        Assert.False(File.Exists(shortcut));
        Assert.Null(SettingsPageInfo.Read(host.Paths));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetStringAsync(url)); // the page is gone
        Assert.Equal(children, ChildPids()); // no process of hers is left
        lock (log) Assert.Contains("the companion stopped", log);
    }

    [Fact]
    public async Task Switches_keep_her_off_and_the_link_does_not_notice()
    {
        using var d = new Dirs();
        var link = new FakeLink();
        var log = new List<string>();

        File.WriteAllText(Path.Combine(d.Runtime, GameCompanion.NoCompanionSwitch), "");
        var g = StartHer(d, link, log);
        await g.Starting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(g.Host);
        lock (log) Assert.Contains(log, l => l.StartsWith("the companion stays off: the no-companion switch is in"));
        File.Delete(Path.Combine(d.Runtime, GameCompanion.NoCompanionSwitch));

        d.Settings("""{"in_game": false}""");
        g = StartHer(d, link, log);
        await g.Starting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(g.Host);
        lock (log) Assert.Contains(log, l => l.StartsWith("the companion stays off in game: in_game is false"));
        Assert.Equal(0, link.HudSets);
        Assert.False(File.Exists(Path.Combine(d.Data, "companion.pid")));
        g.Stop(TimeSpan.FromSeconds(1)); // nothing to stop: fine
    }

    [Fact]
    public async Task Another_companion_keeps_her_off()
    {
        using var d = new Dirs();
        using var other = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            File.WriteAllText(Path.Combine(d.Data, "companion.pid"), $$"""{"pid": {{other.Id}}, "started": {{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}}""");
            var log = new List<string>();
            var g = StartHer(d, new FakeLink(), log);
            await g.Starting.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(CompanionHost.Off, g.Host!.State);
            Assert.Null(g.Host.PageUrl);
            Assert.False(File.Exists(Path.Combine(d.Runtime, "Vesper.url")));
            lock (log) Assert.Contains(log, l => l.Contains($"another Vesper is running (pid {other.Id}"));
            g.Stop(TimeSpan.FromSeconds(2));
        }
        finally
        {
            other.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task Without_a_way_to_talk_she_still_comes_up_for_the_page()
    {
        using var d = new Dirs();
        d.Settings("""{"mode": "api", "api_base": "https://api.example.com/v1", "api_key_env": "VESPER_TEST_NO_SUCH_VAR", "voice": "off"}""");
        var log = new List<string>();
        var link = new FakeLink();
        var g = StartHer(d, link, log);
        await g.Starting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CompanionHost.Running, g.Host!.State);
        Assert.NotNull(g.Host.PageUrl);
        Assert.True(await Eventually(() => link.LastHud?["reply"]?.ToString().Contains("/settings") == true), "the HUD says how to set her up");
        lock (log) Assert.Contains(log, l => l.Contains("companion error: no API key for https://api.example.com/v1"));
        g.Stop(TimeSpan.FromSeconds(5));
    }

    // ------------------------------------------------------------------ child processes of this process

    private static HashSet<int> ChildPids()
    {
        var me = Environment.ProcessId;
        var o = new HashSet<int>();
        var snap = CreateToolhelp32Snapshot(0x2, 0); // TH32CS_SNAPPROCESS
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            return o;
        try
        {
            var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            for (var ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
            {
                if (e.th32ParentProcessID == me)
                    o.Add((int)e.th32ProcessID);
            }
        }
        finally
        {
            CloseHandle(snap);
        }
        return o;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    private static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32 e);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    private static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32 e);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);
}
