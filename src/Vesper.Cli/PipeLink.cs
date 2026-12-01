using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Vesper.Companion.Link;
using Vesper.Core.Json;
using CoreLink = Vesper.Core.Link;

namespace Vesper.Cli;

/// <summary>
/// Vesper Link for a companion running outside the game (<c>vesper companion run|ask</c>): her <see cref="ILink"/>
/// calls go over the plugin's named pipe. Calls may overlap (her snapshot asks four things at once while the HUD
/// task sends), so each call takes an idle connection or opens one; a connection goes back to the pool only after a
/// clean reply, so a timed-out or broken one is never reused. The plugin serves a few connections at a time and the
/// client waits its turn (busy pipe) for up to 3 s.
/// </summary>
public sealed class PipeLink : ILink, IDisposable
{
    const int KeepIdle = 3;
    readonly ConcurrentBag<CoreLink.LinkClient> _idle = [];
    readonly Func<CoreLink.LinkClient> _open;

    public PipeLink(Func<CoreLink.LinkClient>? open = null) => _open = open ?? (() => new CoreLink.LinkClient());

    public Task<JsonNode?> CallAsync(string method, JsonObject? args = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
        Task.Run(() => Call(method, args, timeout), ct);

    JsonNode? Call(string method, JsonObject? args, TimeSpan? timeout)
    {
        var client = _idle.TryTake(out var c) ? c : _open();
        try
        {
            // Python's companion waited as long as the plugin took; a little past the plugin's own 5 s answer
            // limit keeps a stuck pipe from holding her up forever
            var parameters = (args ?? []).Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value is null ? null : PyJson.Loads(kv.Value.ToJsonString())));
            var result = client.Call(method, parameters, timeout is { } t ? t + TimeSpan.FromSeconds(1) : null);
            if (_idle.Count < KeepIdle) _idle.Add(client);
            else client.Dispose();
            return result is null ? null : JsonNode.Parse(PyJson.Dumps(result));
        }
        catch (CoreLink.LinkNotConnectedException e)
        {
            client.Dispose();
            throw new LinkNotConnectedException(e.Message);
        }
        catch (CoreLink.LinkException e)
        {
            // the plugin answered with an error: the connection is fine, unless the call timed out mid-reply
            if (e.Message.StartsWith("Vesper Link did not answer", StringComparison.Ordinal)) client.Dispose();
            else if (_idle.Count < KeepIdle) _idle.Add(client);
            else client.Dispose();
            throw new LinkException(e.Message);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        while (_idle.TryTake(out var c)) c.Dispose();
    }
}
