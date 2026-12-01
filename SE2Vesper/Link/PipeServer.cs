using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SE2Vesper.Link;

/// <summary>
/// Line-delimited JSON over a named pipe that only the current Windows user can open. Each connection is served
/// sequentially; several connections can be open at once. Never throws into the caller: errors go to the log.
/// </summary>
public sealed class PipeServer : IDisposable
{
    public delegate Task<object?> Handler(string method, Params p, CancellationToken ct);

    private const int MaxLine = 4 * 1024 * 1024;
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
                _log($"pipe: {e.GetType().Name}: {e.Message}");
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
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 64 * 1024, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 64 * 1024, leaveOpen: true) { AutoFlush = false, NewLine = "\n" };
        while (!ct.IsCancellationRequested && pipe.IsConnected)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                return;
            if (line.Length == 0)
                continue;
            string response = line.Length > MaxLine
                ? Error(null, "request too large")
                : await Respond(line, ct).ConfigureAwait(false);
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
            _log($"request failed: {e}");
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
