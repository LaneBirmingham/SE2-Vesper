using System.Text.Json;
using System.Text.Json.Nodes;
using SE2Vesper.Link;
using Companion = Vesper.Companion.Link;

namespace SE2Vesper.Hosting;

/// <summary>
/// Vesper's way into Vesper Link inside the game: <see cref="LinkHost.Handle"/> called in process, with the same
/// JSON in and out as the pipe (params as the request's <c>params</c>, the result serialized with
/// <see cref="Protocol.Json"/>, the plugin's error text as the error). Game methods wait in the link's queue for the
/// game thread's next tick like a pipe request; LinkHost completes them with continuations that run asynchronously,
/// so nothing of hers ever runs on the game thread, and nothing here waits on it synchronously.
/// </summary>
public sealed class InProcessLink : Companion.ILink, IDisposable
{
    public delegate Task<object?> Handler(string method, Params p, CancellationToken ct);

    private readonly Handler _handle;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _closed = new();

    /// <param name="handle">The link host's request entry (<see cref="LinkHost.Handle"/>).</param>
    /// <param name="log">The plugin log, for internal errors (as the pipe logs them).</param>
    public InProcessLink(Handler handle, Action<string>? log = null)
    {
        _handle = handle;
        _log = log;
    }

    public async Task<JsonNode?> CallAsync(string method, JsonObject? args = null, TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        if (_closed.IsCancellationRequested)
            throw new Companion.LinkNotConnectedException("Vesper Link stopped");
        var p = new Params(args is null ? default : JsonSerializer.SerializeToElement(args));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed.Token);
        if (timeout is { } t && t > TimeSpan.Zero && t != Timeout.InfiniteTimeSpan)
            cts.CancelAfter(t);
        object? result;
        try
        {
            result = await _handle(method, p, cts.Token).ConfigureAwait(false);
        }
        catch (LinkException e)
        {
            throw new Companion.LinkException(e.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (_closed.IsCancellationRequested)
                throw new Companion.LinkNotConnectedException("Vesper Link stopped");
            throw new Companion.LinkException($"Vesper Link did not answer within {timeout?.TotalSeconds ?? 0:0.#} s");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log?.Invoke($"request failed: {e}");
            throw new Companion.LinkException($"internal error: {e.GetType().Name}: {e.Message}");
        }
        // as the pipe writes it: the reply's result is an object-typed property, serialized by its runtime type
        return JsonSerializer.SerializeToNode(result, Protocol.Json);
    }

    /// <summary>The link is going away: calls in flight end, later ones fail as "not connected".</summary>
    public void Dispose()
    {
        if (_closed.IsCancellationRequested)
            return;
        _closed.Cancel();
    }
}
