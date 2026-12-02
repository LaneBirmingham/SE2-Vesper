using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Vesper.Companion.Brains;
using Vesper.Companion.Hosting;

namespace Vesper.Companion.Settings;

/// <summary>
/// Her settings page: one self-contained page (embedded <c>page.html</c>) and its JSON calls, on 127.0.0.1 only
/// (HttpListener, or a socket server where http.sys refuses; the settings' port, else the next free one).
/// The page can store API keys and send her lines that start jobs, so everything is refused unless:
/// <list type="bullet">
/// <item>the path starts with this session's random token (<c>/&lt;token&gt;/...</c>; anything else is a 404);</item>
/// <item>the Host header is this server (127.0.0.1 or localhost with its port), so a web page whose name a DNS
/// rebinding points at 127.0.0.1 is refused;</item>
/// <item>an Origin header, when sent, is this server; writes (POST) must send one, as JSON, so another web page cannot
/// post a form here; a browser's cross-site request (Sec-Fetch-Site) is refused outright.</item>
/// </list>
/// Keys are never sent back (only whether one is stored). Responses are not cached, not framed, and the page runs
/// under a content security policy that allows only its own inline script and style (a per-response nonce) and calls
/// to itself.
/// </summary>
internal sealed class SettingsServer : IAsyncDisposable
{
    const string PageResource = "Vesper.Companion.Settings.page.html";

    /// <summary>The largest request body the page sends (a setting, a key, a typed line are far smaller).</summary>
    internal const int MaxRequestBody = 64 * 1024;

    static readonly Lazy<string> PageHtml = new(() =>
    {
        using var s = typeof(SettingsServer).Assembly.GetManifestResourceStream(PageResource)
                      ?? throw new InvalidOperationException($"{PageResource} is missing from the build");
        return new StreamReader(s, Encoding.UTF8).ReadToEnd();
    });

    readonly string _token = Base64Url(RandomNumberGenerator.GetBytes(32));
    readonly SettingsApi _api;
    ILocalHttpServer? _http;
    volatile int _port;

    SettingsServer(CompanionHost host) => _api = new SettingsApi(host);

    /// <summary>Starts serving on <paramref name="port"/> or one of the next 20 (0: any free one).</summary>
    public static SettingsServer Start(CompanionHost host, int port, bool tryHttpListener = true)
    {
        var s = new SettingsServer(host);
        s._http = LocalHttp.Start(s.HandleAsync, tryHttpListener, port, tries: 20, gate: s.Guard, maxBody: MaxRequestBody);
        s._port = s._http.Port;
        return s;
    }

    public int Port => _port;

    /// <summary>The page, with its token: the only way in.</summary>
    public string Url => $"http://127.0.0.1:{_port}/{_token}/";

    /// <summary>"HttpListener" or "TcpListener".</summary>
    public string Transport => _http?.Kind ?? "";

    public async ValueTask DisposeAsync()
    {
        if (_http is { } h) await h.DisposeAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the guard

    /// <summary>Everything above that a request's head shows (address, token, origin, method, type), checked before its
    /// body is read; null lets it through.</summary>
    internal HttpResponseData? Guard(HttpRequestData req) => Check(req, out _);

    HttpResponseData? Check(HttpRequestData req, out string rest)
    {
        rest = "";
        var port = _port;
        if (port == 0 || !SameServer(req.Header("Host"), port, "")) return Text(421, "this page answers only on its own address");
        if (!TokenPath(req.Path, out var after)) return Text(404, "not found");
        var origin = req.Header("Origin");
        if (origin is not null && !SameServer(origin, port, "http://")) return Text(403, "refused: another site");
        if (string.Equals(req.Header("Sec-Fetch-Site"), "cross-site", StringComparison.OrdinalIgnoreCase))
            return Text(403, "refused: another site");
        if (after is null) return Redirect($"/{_token}/");
        if (req.Method is not ("GET" or "HEAD"))
        {
            if (req.Method != "POST") return Text(405, "GET or POST");
            if (origin is null) return Text(403, "refused: a change must come from the page");
            if (!(req.Header("Content-Type") ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                return Text(415, "JSON only");
        }
        rest = after;
        return null;
    }

    internal async Task<HttpResponseData> HandleAsync(HttpRequestData req, CancellationToken ct)
    {
        if (Check(req, out var rest) is { } refused) return refused;
        var read = req.Method is "GET" or "HEAD";
        if (rest.Length == 0) return read ? Page() : Text(405, "GET");
        if (rest.StartsWith("api/", StringComparison.Ordinal))
            return await _api.HandleAsync(req.Method, rest[4..], req.Query, req.Body, ct).ConfigureAwait(false);
        return Text(404, "not found");
    }

    /// <summary>"/&lt;token&gt;/rest": true with rest ("" for the page); "/&lt;token&gt;": true with null (a redirect
    /// to the page). The token is compared in constant time.</summary>
    bool TokenPath(string path, out string? rest)
    {
        rest = null;
        if (!path.StartsWith('/')) return false;
        var end = path.IndexOf('/', 1);
        var segment = end < 0 ? path[1..] : path[1..end];
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(segment), Encoding.ASCII.GetBytes(_token)))
            return false;
        rest = end < 0 ? null : path[(end + 1)..];
        return true;
    }

    /// <summary>A Host (no scheme) or Origin (<paramref name="scheme"/> "http://") naming this server.</summary>
    static bool SameServer(string? value, int port, string scheme) =>
        value is not null
        && (string.Equals(value, $"{scheme}127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, $"{scheme}localhost:{port}", StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ responses

    internal static Dictionary<string, string> Headers(string csp = "default-src 'none'; frame-ancestors 'none'") => new()
    {
        ["Cache-Control"] = "no-store",
        ["X-Content-Type-Options"] = "nosniff",
        ["Referrer-Policy"] = "no-referrer",
        ["X-Frame-Options"] = "DENY",
        ["Cross-Origin-Resource-Policy"] = "same-origin",
        ["Content-Security-Policy"] = csp,
    };

    static HttpResponseData Page()
    {
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(18));
        var html = PageHtml.Value.Replace("{{nonce}}", nonce, StringComparison.Ordinal);
        var csp = $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; connect-src 'self'; " +
                  "img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        return new HttpResponseData(200, Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8", Headers(csp));
    }

    internal static HttpResponseData Text(int status, string text) =>
        new(status, Encoding.UTF8.GetBytes(text + "\n"), "text/plain; charset=utf-8", Headers());

    static HttpResponseData Redirect(string to)
    {
        var h = Headers();
        h["Location"] = to;
        return new HttpResponseData(302, [], null, h);
    }

    internal static HttpResponseData Json(int status, JsonNode body) =>
        new(status, Encoding.UTF8.GetBytes(body.ToJsonString()), "application/json; charset=utf-8", Headers());

    static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
