using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Companion.Brains;

/// <summary>
/// A minimal MCP server for her tools (Streamable HTTP, JSON responses, tools only) on 127.0.0.1, with a per-session
/// bearer token (Python: <c>claude_brain.ToolServer</c>). The Claude Code chat session calls her tools here, so a
/// tool call runs in this process, next to the jobs, the voice and the HUD.
/// </summary>
public sealed class ToolServer : IAsyncDisposable
{
    public const string Name = "vesper";

    /// <summary>The largest request taken (a tool call is a few hundred bytes).</summary>
    internal const int MaxRequestBody = 1024 * 1024;

    /// <summary>MCP protocol versions this server speaks (it echoes the client's when it is one of them).</summary>
    public static readonly IReadOnlyList<string> Protocols = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    readonly IReadOnlyDictionary<string, ToolFn> _tools;
    readonly Action<string, JsonObject> _onCall;
    readonly bool _tryHttpListener;
    readonly string _session = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    ILocalHttpServer? _server;

    /// <param name="onCall">Hears about each tool call before it runs.</param>
    /// <param name="tryHttpListener">False: straight to the socket server (tests run both).</param>
    public ToolServer(IReadOnlyDictionary<string, ToolFn> tools, Action<string, JsonObject> onCall, bool tryHttpListener = true)
    {
        _tools = tools;
        _onCall = onCall;
        _tryHttpListener = tryHttpListener;
    }

    /// <summary>The bearer token a client needs (Python's <c>secrets.token_urlsafe(24)</c>).</summary>
    public string Token { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public string Url { get; private set; } = "";

    /// <summary>Which HTTP server it runs on ("HttpListener" or "TcpListener").</summary>
    public string Transport => _server?.Kind ?? "";

    public Task<string> StartAsync()
    {
        _server ??= LocalHttp.Start(HandleAsync, _tryHttpListener, gate: Gate, maxBody: MaxRequestBody);
        Url = $"http://127.0.0.1:{_server.Port}/mcp";
        return Task.FromResult(Url);
    }

    public async Task CloseAsync()
    {
        var s = _server;
        _server = null;
        if (s is not null) await s.DisposeAsync();
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    static string Version()
    {
        var v = typeof(ToolServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(ToolServer).Assembly.GetName().Version?.ToString() ?? "0";
        var plus = v.IndexOf('+');
        return plus >= 0 ? v[..plus] : v;
    }

    bool Authorized(HttpRequestData r) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(r.Header("Authorization") ?? ""),
            Encoding.UTF8.GetBytes($"Bearer {Token}"));

    static HttpResponseData Json(JsonNode node, int status = 200, Dictionary<string, string>? headers = null) =>
        new(status, Encoding.UTF8.GetBytes(PyJson.Dumps(node)), "application/json; charset=utf-8", headers);

    /// <summary>The path and the token, checked before a body is read (null: on to <see cref="HandleAsync"/>).</summary>
    HttpResponseData? Gate(HttpRequestData r)
    {
        if (r.Path != "/mcp") return new HttpResponseData(404);
        if (r.Method is not ("GET" or "POST" or "DELETE"))
            return new HttpResponseData(405, Headers: new Dictionary<string, string> { ["Allow"] = "GET, POST, DELETE" });
        return Authorized(r) ? null : new HttpResponseData(401);
    }

    async Task<HttpResponseData> HandleAsync(HttpRequestData r, CancellationToken ct)
    {
        if (Gate(r) is { } refused) return refused;
        switch (r.Method)
        {
            case "GET": // no server-to-client stream: tools only
                return Authorized(r) ? new HttpResponseData(405, Headers: new Dictionary<string, string> { ["Allow"] = "POST, DELETE" })
                    : new HttpResponseData(401);
            case "DELETE":
                return new HttpResponseData(Authorized(r) ? 200 : 401);
            case "POST":
                break;
            default:
                return new HttpResponseData(405, Headers: new Dictionary<string, string> { ["Allow"] = "GET, POST, DELETE" });
        }
        if (!Authorized(r)) return new HttpResponseData(401);
        JsonNode? msg;
        try
        {
            msg = JsonNode.Parse(Encoding.UTF8.GetString(r.Body));
        }
        catch (JsonException)
        {
            return Json(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = null,
                ["error"] = new JsonObject { ["code"] = -32700, ["message"] = "parse error" },
            }, 400);
        }
        var batch = msg is JsonArray a ? a.ToList() : [msg];
        var replies = new List<JsonObject>();
        foreach (var m in batch)
            if (m is JsonObject o && await RpcAsync(o, ct) is { } reply) replies.Add(reply);
        if (replies.Count == 0) return new HttpResponseData(202);
        return Json(msg is JsonArray ? new JsonArray(replies.Select(x => (JsonNode?)x).ToArray()) : replies[0],
            headers: new Dictionary<string, string> { ["Mcp-Session-Id"] = _session });
    }

    /// <summary>One JSON-RPC message; null for a notification.</summary>
    public async Task<JsonObject?> RpcAsync(JsonObject msg, CancellationToken ct = default)
    {
        var method = msg["method"];
        var mid = msg["id"];
        var parms = msg["params"] as JsonObject ?? [];
        if (mid is null) return null;
        JsonNode result;
        switch (method is JsonValue mv && mv.GetValueKind() == JsonValueKind.String ? mv.GetValue<string>() : null)
        {
            case "initialize":
                var asked = parms["protocolVersion"] is JsonValue pv && pv.GetValueKind() == JsonValueKind.String ? pv.GetValue<string>() : null;
                result = new JsonObject
                {
                    ["protocolVersion"] = asked is not null && Protocols.Contains(asked) ? asked : Protocols[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = Name, ["version"] = Version() },
                };
                break;
            case "ping":
                result = new JsonObject();
                break;
            case "tools/list":
                result = new JsonObject { ["tools"] = BrainTools.McpTools() };
                break;
            case "tools/call":
                var name = parms["name"] is { } n ? Py.Str(n) : "";
                var args = parms["arguments"] as JsonObject ?? [];
                _onCall(name, args);
                var o = await BrainTools.CallAsync(_tools, name, args, ct);
                result = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Py.Head(PyJson.Dumps(o), 6000) }),
                    ["isError"] = o is JsonObject err && err.ContainsKey("error") && err.Count == 1,
                };
                break;
            default:
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = mid.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"no method {Py.Str(method)}" },
                };
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = mid.DeepClone(), ["result"] = result };
    }
}
