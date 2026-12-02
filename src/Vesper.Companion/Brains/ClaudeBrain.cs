using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vesper.Companion.Processes;

namespace Vesper.Companion.Brains;

/// <summary>
/// Vesper through Claude Code on the player's PC: on their Anthropic API key when one is given (Anthropic's terms ask
/// third-party apps to use an API key, not a Claude subscription), else however their Claude Code is signed in.
/// One Claude Code session stays open for the conversation (<c>claude -p</c> with stream-json in and out), so a turn
/// costs no start-up: the player's words go in as a line, her reply streams back token by token. It runs with no
/// built-in tools, none of the player's settings, hooks or CLAUDE.md files, and one MCP server: her own tools,
/// served from this process (<see cref="ToolServer"/>). The session is replaced every <c>turns</c> exchanges (and
/// when it dies), with the last few exchanges passed on, so the conversation never grows past what a quick model
/// answers fast.
/// </summary>
public sealed class ClaudeBrain : IBrain
{
    public const int TurnTimeoutS = 120;

    readonly List<string> _exe;
    readonly string _model;
    readonly string _effort;
    readonly string? _apiKey;
    readonly Func<CancellationToken, Task<string>> _snapshot;
    readonly ToolServer _server;
    readonly int _maxTurns;
    readonly string _dir;
    readonly ChildProcesses _children;
    readonly bool _ownChildren;
    readonly SemaphoreSlim _lock = new(1, 1);
    readonly CancellationTokenSource _closing = new();
    readonly string _promptFile;
    readonly string _mcpFile;
    Process? _proc;
    FileStream? _stderr;
    Task? _stderrPump;
    int _turns;
    bool _fresh = true; // the next message opens a new session: it carries the recap
    List<(string User, string Vesper)> _recent = [];
    Action<string, JsonObject>? _onTool;
    Task? _refresh;
    volatile bool _closed;

    /// <param name="exe">The executable, or a command that runs one (tests: a fake Claude Code).</param>
    /// <param name="workdir">Where the session runs and keeps its files (default: persona/ in the data dir).</param>
    /// <param name="children">The job object the session joins (null: one of its own).</param>
    /// <param name="apiKey">The Anthropic API key Claude Code runs on (ANTHROPIC_API_KEY); null: its environment's
    /// key or its own sign-in.</param>
    public ClaudeBrain(IReadOnlyList<string> exe, string model, string effort, IReadOnlyDictionary<string, ToolFn> tools,
        Func<CancellationToken, Task<string>> snapshot, int turns = 20, string? workdir = null,
        ChildProcesses? children = null, bool tryHttpListener = true, string? apiKey = null)
    {
        _exe = [.. exe];
        _model = model;
        _effort = effort;
        _apiKey = apiKey is { Length: > 0 } ? apiKey : null;
        _snapshot = snapshot;
        _server = new ToolServer(tools, ToolCalled, tryHttpListener);
        _maxTurns = turns;
        _dir = workdir ?? CompanionPaths.Default().PersonaDir;
        _children = children ?? new ChildProcesses();
        _ownChildren = children is null;
        var pid = Environment.ProcessId; // per process: `vesper companion ask` may run next to her
        _promptFile = Path.Combine(_dir, $"persona-{pid}.md");
        _mcpFile = Path.Combine(_dir, $"mcp-{pid}.json");
        Label = $"Claude Code ({(model.Length > 0 ? model : "its default model")}{(_apiKey is null ? "" : ", Anthropic API key")})";
    }

    public string Label { get; }

    /// <summary>The tool server's transport, for the log ("HttpListener" or "TcpListener").</summary>
    public string ToolTransport => _server.Transport;

    /// <summary>How long a turn may take (tests shorten it).</summary>
    internal TimeSpan TurnTimeout { get; set; } = TimeSpan.FromSeconds(TurnTimeoutS);

    void ToolCalled(string name, JsonObject args) => _onTool?.Invoke(name, args);

    /// <summary>The command line. Files for the prompt and the MCP config keep it plain (an npm install runs
    /// claude.cmd through cmd.exe, which would cut a multi-line argument).</summary>
    public List<string> Command()
    {
        List<string> cmd =
        [
            .. _exe, "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--include-partial-messages", "--system-prompt-file", _promptFile, "--tools", "",
            "--strict-mcp-config", "--mcp-config", _mcpFile,
            "--allowedTools", $"mcp__{ToolServer.Name}", "--permission-mode", "dontAsk",
            "--setting-sources", "project", "--no-session-persistence", "--disable-slash-commands",
        ];
        if (_model.Length > 0) cmd.AddRange(["--model", _model]);
        if (_effort.Length > 0) cmd.AddRange(["--effort", _effort]);
        return cmd;
    }

    /// <summary>Checks Claude Code is signed in, opens the tool server and the session (so the first words get a
    /// quick answer). Throws <see cref="BrainUnavailableException"/> when Claude Code cannot answer.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (await SignedOutAsync(ct))
            throw new BrainUnavailableException("Claude Code has no Anthropic API key and is not signed in: " +
                                                "`vesper companion setup --claude-key` (or her settings page), or give her " +
                                                "an OpenAI-compatible endpoint: `vesper companion setup --mode api --key`");
        Directory.CreateDirectory(_dir);
        TextFiles.Write(_promptFile, Prompts.Persona + Prompts.ClaudeFrame + GameText.Rule + "\n");
        var url = await _server.StartAsync();
        var cfg = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [ToolServer.Name] = new JsonObject
                {
                    ["type"] = "http", ["url"] = url,
                    ["headers"] = new JsonObject { ["Authorization"] = $"Bearer {_server.Token}" },
                },
            },
        };
        TextFiles.Write(_mcpFile, PyJson.Dumps(cfg, indent: 1));
        await _lock.WaitAsync(ct);
        try
        {
            await SpawnAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    ProcessStartInfo StartInfo(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(_exe[0])
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (_apiKey is not null) psi.Environment[Config.AnthropicKeyEnv] = _apiKey;
        return psi;
    }

    /// <summary>How long <c>claude auth status</c> may take (tests shorten it).</summary>
    internal TimeSpan AuthTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>True only when Claude Code says plainly that nobody is signed in (and no API key stands in).</summary>
    async Task<bool> SignedOutAsync(CancellationToken ct)
    {
        if (_apiKey is not null || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Config.AnthropicKeyEnv))) return false;
        Process? p = null;
        Task<string>? stdout = null, stderr = null;
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            p = _children.Start(StartInfo([.. _exe.Skip(1), "auth", "status"]));
            p.StandardInput.Close(); // nothing to read: never let it wait on input
            stderr = p.StandardError.ReadToEndAsync(reads.Token); // like DEVNULL: never let it fill up
            stdout = p.StandardOutput.ReadToEndAsync(reads.Token);
            var outText = await stdout.WaitOrAbandonAsync(AuthTimeout, reads, ct);
            return JsonNode.Parse(outText).Get("loggedIn") is JsonValue v && v.GetValueKind() == JsonValueKind.False;
        }
        catch (Exception)
        {
            return false; // an older Claude Code, a slow start, a cancel: let the session tell
        }
        finally
        {
            if (p is not null)
            {
                // Its reads end before it is disposed (or are observed): a read faulting under a disposed stream,
                // with nobody looking, would end the game.
                reads.Cancel();
                await ChildProcesses.KillTreeAsync(p, TimeSpan.FromSeconds(2));
                await Background.SettleAsync(TimeSpan.FromSeconds(2), stdout, stderr);
                p.Dispose();
            }
        }
    }

    async Task SpawnAsync()
    {
        await StopSessionAsync();
        var psi = StartInfo(Command().Skip(1));
        psi.WorkingDirectory = _dir;
        psi.Environment.Remove("CLAUDECODE"); // a nested session would refuse to start
        psi.Environment["CLAUDE_CODE_DISABLE_CLAUDE_MDS"] = "1"; // the player's own instructions are not hers
        Directory.CreateDirectory(_dir);
        _stderr = new FileStream(Path.Combine(_dir, "session.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1);
        var p = _children.Start(psi);
        _proc = p;
        var log = _stderr;
        _stderrPump = Task.Run(async () =>
        {
            try
            {
                await p.StandardError.BaseStream.CopyToAsync(log);
            }
            catch (Exception)
            {
                // the session or the log closed: either way nothing more to keep
            }
        });
        _turns = 0;
        _fresh = true;
    }

    async Task StopSessionAsync()
    {
        var p = Interlocked.Exchange(ref _proc, null);
        if (p is not null)
        {
            try
            {
                if (!p.HasExited)
                {
                    var ended = false;
                    try
                    {
                        p.StandardInput.Close();
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await p.WaitForExitAsync(cts.Token);
                        ended = true;
                    }
                    catch (Exception)
                    {
                        // did not end on its own
                    }
                    if (!ended) await ChildProcesses.KillTreeAsync(p); // never leave the session running
                }
            }
            finally
            {
                p.Dispose();
            }
        }
        var pump = Interlocked.Exchange(ref _stderrPump, null);
        if (pump is not null) await Task.WhenAny(pump, Task.Delay(1000));
        var log = Interlocked.Exchange(ref _stderr, null);
        log?.Dispose();
    }

    string Message(string text, string snap)
    {
        var parts = new List<string>();
        if (_fresh && _recent.Count > 0)
        {
            var lines = _recent.Select(r => $"Player: {Py.Head(r.User, 400)}\nVesper: {Py.Head(r.Vesper, 400)}");
            parts.Add("Earlier in this conversation (your session was refreshed, carry on from it):\n" + string.Join("\n", lines));
        }
        parts.Add($"[live snapshot, local time {DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)}]\n{GameText.Frame(snap)}");
        parts.Add(text.StartsWith("[job", StringComparison.Ordinal) ? text : $"[player] {text}");
        return string.Join("\n\n", parts);
    }

    public async Task<string> TurnAsync(string text, Action<string> onText, Action<string, JsonObject> onTool,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_closed) throw new BrainException("Vesper's chat is shut down");
            if (_proc is null || _proc.HasExited || _turns >= _maxTurns)
                await SpawnAsync(); // gone, or due for renewal and the background renewal has not run yet
            var snap = await _snapshot(ct);
            var proc = _proc!;
            var line = PyJson.Dumps(new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = Message(text, snap) },
            });
            _onTool = onTool;
            string reply;
            using var turn = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
            try
            {
                await proc.StandardInput.WriteAsync(line + "\n");
                await proc.StandardInput.FlushAsync(turn.Token);
                _fresh = false;
                // on a timeout or a cancel the read is cancelled and observed: it ends when the session is stopped
                // below, and a fault from it nobody saw would end the game
                reply = await ReadTurnAsync(proc, onText, turn.Token).WaitOrAbandonAsync(TurnTimeout, turn, turn.Token);
            }
            catch (TurnFailedException)
            {
                _turns++; // the turn ended properly: the session is in step
                throw;
            }
            catch (TimeoutException)
            {
                turn.Cancel();
                await StopSessionAsync();
                throw new BrainException($"Claude Code did not answer in {(int)TurnTimeout.TotalSeconds} s");
            }
            catch (Exception e)
            {
                // Anything else (the session died, a cancel) leaves the session's output out of step with the turns:
                // the next turn starts a new one, with the recap.
                turn.Cancel();
                await StopSessionAsync();
                if (e is IOException or ObjectDisposedException && !ct.IsCancellationRequested && !_closing.IsCancellationRequested)
                    throw new BrainException($"the Claude Code session stopped: {e.Message}");
                throw;
            }
            finally
            {
                _onTool = null;
            }
            _turns++;
            _recent = [.. _recent, (text, reply)];
            if (_recent.Count > 6) _recent = _recent[^6..];
            if (_turns >= _maxTurns) _refresh = RenewAsync(); // not while she is waited on
            return reply;
        }
        finally
        {
            _lock.Release();
        }
    }

    async Task RenewAsync()
    {
        try
        {
            await _lock.WaitAsync(_closing.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (_turns >= _maxTurns && !_closed) await SpawnAsync();
        }
        catch (Exception)
        {
            // the next turn tries again
        }
        finally
        {
            _lock.Release();
        }
    }

    sealed class SessionEndedException(string message) : IOException(message);

    async Task<string> ReadTurnAsync(Process proc, Action<string> onText, CancellationToken ct)
    {
        var reply = new StringBuilder();

        void Emit(string chunk)
        {
            if (ct.IsCancellationRequested) return; // timed out: nothing more goes out
            try
            {
                onText(chunk);
            }
            catch (Exception)
            {
                // the voice or HUD failing must not cut the turn off midway
            }
        }

        while (true)
        {
            var raw = await proc.StandardOutput.ReadLineAsync(ct);
            if (raw is null)
            {
                await WaitForStderrAsync();
                throw new SessionEndedException($"it ended ({TailLog()})");
            }
            JsonNode? ev;
            try
            {
                ev = JsonNode.Parse(raw);
            }
            catch (JsonException)
            {
                continue;
            }
            var kind = Py.Str(ev.Get("type"));
            if (kind == "stream_event")
            {
                var e = ev.Get("event");
                var etype = Py.Str(e.Get("type"));
                if (etype == "content_block_start" && Py.Str(e.Get("content_block").Get("type")) == "text")
                {
                    if (reply.Length > 0 && reply[^1] is not (' ' or '\n'))
                    {
                        Emit(" ");
                        reply.Append(' ');
                    }
                }
                else if (etype == "content_block_delta" && Py.Str(e.Get("delta").Get("type")) == "text_delta")
                {
                    var chunk = e.Get("delta").Get("text") is JsonValue tv && tv.GetValueKind() == JsonValueKind.String ? tv.GetValue<string>() : "";
                    reply.Append(chunk);
                    Emit(chunk);
                }
            }
            else if (kind == "result")
            {
                if (Py.Truthy(ev.Get("is_error")) || Py.Str(ev.Get("subtype")) != "success")
                {
                    var why = Py.Truthy(ev.Get("result")) ? ev.Get("result") : ev.Get("subtype");
                    throw new TurnFailedException($"Claude Code: {Py.Str(why)}");
                }
                var final = Py.Truthy(ev.Get("result")) ? Py.Str(ev.Get("result")).Trim() : "";
                if (reply.ToString().Trim().Length == 0 && final.Length > 0)
                {
                    Emit(final);
                    return final;
                }
                return reply.ToString().Trim();
            }
        }
    }

    async Task WaitForStderrAsync()
    {
        if (_stderrPump is { } pump) await Task.WhenAny(pump, Task.Delay(1000));
    }

    string TailLog()
    {
        try
        {
            using var f = new FileStream(Path.Combine(_dir, "session.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var n = (int)Math.Min(300, f.Length);
            f.Seek(-n, SeekOrigin.End);
            var buf = new byte[n];
            f.ReadExactly(buf);
            var tail = Encoding.UTF8.GetString(buf).Trim();
            return tail.Length > 0 ? tail.Split('\n')[^1].TrimEnd('\r') : "no output";
        }
        catch (IOException)
        {
            return "no log";
        }
        catch (UnauthorizedAccessException)
        {
            return "no log";
        }
    }

    /// <summary>Ends the session (a turn in progress then fails at once) and the tool server; no turn starts after.</summary>
    public async Task CloseAsync()
    {
        _closed = true;
        _closing.Cancel();
        if (_refresh is { } r)
        {
            try
            {
                await r;
            }
            catch (Exception)
            {
                // the renewal gives up when she closes
            }
        }
        await StopSessionAsync();
        await _server.CloseAsync();
        foreach (var f in new[] { _promptFile, _mcpFile })
        {
            try
            {
                File.Delete(f);
            }
            catch (IOException)
            {
                // in use or gone: harmless
            }
            catch (UnauthorizedAccessException)
            {
                // the same
            }
        }
        if (_ownChildren) _children.Dispose();
    }
}
