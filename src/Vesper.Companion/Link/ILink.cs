using System.Text.Json.Nodes;

namespace Vesper.Companion.Link;

/// <summary>
/// How Vesper calls Vesper Link (the plugin's methods: <c>world.snapshot</c>, <c>hud.set</c>, <c>mission.*</c>...).
/// In the game this is an in-process call into the plugin's <c>LinkHost.Handle</c>; in <c>vesper companion run</c>
/// it is the named pipe client (Vesper.Core). Both carry the same JSON: params are the request's <c>params</c>
/// object (null values left out), the result is the reply's <c>result</c>.
/// </summary>
public interface ILink
{
    /// <summary>Calls one method. Throws <see cref="LinkNotConnectedException"/> when the plugin cannot be reached
    /// (game not running, no plugin, it went away) and <see cref="LinkException"/> when the method answered with an
    /// error (its message is the plugin's error text, shown to the player as is).</summary>
    Task<JsonNode?> CallAsync(string method, JsonObject? args = null, TimeSpan? timeout = null,
        CancellationToken ct = default);
}

/// <summary>The plugin answered with an error, or could not be reached (<c>--json</c> errors name it <c>LinkError</c>).</summary>
public class LinkException(string message) : Exception(message);

/// <summary>The plugin could not be reached (<c>--json</c> errors name it <c>NotConnected</c>).</summary>
public sealed class LinkNotConnectedException(string message) : LinkException(message);
