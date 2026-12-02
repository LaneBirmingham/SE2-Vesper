using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SE2Vesper.Link;

/// <summary>
/// Line-delimited JSON over a named pipe that only the current Windows user can open. Each connection is served
/// sequentially; several connections can be open at once. Never throws into the caller: errors go to the log.
/// A request line is capped while it is read (<see cref="MaxLine"/>): a longer one is answered "request too large"
/// and skipped without being held, so no client can make the game's process buffer without end.
/// </summary>
public sealed class PipeServer : IDisposable
{
    public delegate Task<object?> Handler(string method, Params p, CancellationToken ct);

    internal const int MaxLine = 4 * 1024 * 1024;
    private readonly string _name;
    private readonly Handler _handler;
    private readonly Action<string> _log;
    private readonly int _instances;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _loops = [];

    public PipeServer(string name, Handler handler, Action<string> log, int instances = 4)
    {
        _name = name;
        _handler = handler;
        _log = log;
        _instances = instances;
    }

    public void Start()
    {
        for (int i = 0; i < _instances; i++)
            _loops.Add(Task.Run(() => Loop(_cts.Token)));
    }

    // The plugin's log, never throwing: a throw from it inside a loop's catch would fault a task nobody awaits, and the
    // game makes an unobserved faulted task fatal.
    private void Log(string line)
    {
        try
        {
            _log(line);
        }
        catch (Exception)
        {
            // nothing more to tell
        }
    }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, _instances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                await Serve(pipe, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                Log($"pipe: {e.GetType().Name}: {e.Message}");
                try
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                pipe?.Dispose();
            }
        }
    }

    private async Task Serve(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var reader = new LineReader(pipe, MaxLine);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 64 * 1024, leaveOpen: true) { AutoFlush = false, NewLine = "\n" };
        while (!ct.IsCancellationRequested && pipe.IsConnected)
        {
            var (line, tooLong) = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null && !tooLong)
                return;
            if (!tooLong && line!.Length == 0)
                continue;
            string response = tooLong
                ? Error(null, "request too large")
                : await Respond(line!, ct).ConfigureAwait(false);
            await writer.WriteLineAsync(response.AsMemory(), ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    internal async Task<string> Respond(string line, CancellationToken ct)
    {
        JsonElement? id = null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Error(null, "a request is a JSON object");
            if (root.TryGetProperty("id", out var idEl))
                id = idEl.Clone();
            if (!root.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String)
                return Error(id, "missing \"method\"");
            var p = root.TryGetProperty("params", out var pe) ? new Params(pe.Clone()) : new Params(default);
            object? result = await _handler(m.GetString()!, p, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new Reply { Id = id, Ok = true, Result = result }, Protocol.Json);
        }
        catch (LinkException e)
        {
            return Error(id, e.Message);
        }
        catch (JsonException e)
        {
            return Error(id, $"bad JSON: {e.Message}");
        }
        catch (OperationCanceledException)
        {
            return Error(id, "the link is shutting down");
        }
        catch (Exception e)
        {
            Log($"request failed: {e}");
            return Error(id, $"internal error: {e.GetType().Name}: {e.Message}");
        }
    }

    private static string Error(JsonElement? id, string message) =>
        JsonSerializer.Serialize(new Reply { Id = id, Ok = false, Error = message }, Protocol.Json);

    private sealed record Reply
    {
        public JsonElement? Id { get; init; }
        public bool Ok { get; init; }
        public object? Result { get; init; }
        public string? Error { get; init; }
    }

    /// <summary>Lines of UTF-8 bytes, at most <c>max</c> bytes each while they are read: a longer line is reported as
    /// too long once its end comes, its bytes dropped as they arrive (the connection stays in step).</summary>
    internal sealed class LineReader(Stream stream, int max)
    {
        private readonly byte[] _chunk = new byte[64 * 1024];
        private readonly MemoryStream _line = new();
        private int _start, _end;
        private bool _skipping;

        /// <summary>The next line without its newline (and a trailing CR), (null, false) at the end of the stream, or
        /// (null, true) for a line over the limit.</summary>
        public async Task<(string? Line, bool TooLong)> ReadLineAsync(CancellationToken ct)
        {
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await stream.ReadAsync(_chunk, ct).ConfigureAwait(false);
                    if (_end == 0)
                    {
                        // the end of the stream: a last line without its newline still counts
                        (string?, bool) tail = _skipping ? (null, true) : _line.Length > 0 ? (Take(), false) : (null, false);
                        _skipping = false;
                        return tail;
                    }
                }
                var nl = Array.IndexOf(_chunk, (byte)'\n', _start, _end - _start);
                var stop = nl >= 0 ? nl : _end;
                if (!_skipping)
                {
                    if (_line.Length + (stop - _start) > max)
                    {
                        _skipping = true;
                        _line.SetLength(0);
                    }
                    else
                    {
                        _line.Write(_chunk, _start, stop - _start);
                    }
                }
                _start = nl >= 0 ? nl + 1 : _end;
                if (nl < 0)
                    continue;
                if (_skipping)
                {
                    _skipping = false;
                    return (null, true);
                }
                return (Take(), false);
            }
        }

        private string Take()
        {
            var bytes = _line.GetBuffer().AsSpan(0, (int)_line.Length);
            if (bytes.Length > 0 && bytes[^1] == (byte)'\r')
                bytes = bytes[..^1];
            var text = Encoding.UTF8.GetString(bytes);
            _line.SetLength(0);
            return text;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            Task.WaitAll([.. _loops], TimeSpan.FromSeconds(2));
        }
        catch
        {
            // shutting down anyway
        }
        _cts.Dispose();
    }
}
