using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vesper.Companion.Brains;

/// <param name="Query">The query string with its "?" ("" when none).</param>
internal sealed record HttpRequestData(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body,
    string Query = "")
{
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

internal sealed record HttpResponseData(int Status, byte[]? Body = null, string? ContentType = null,
    IReadOnlyDictionary<string, string>? Headers = null);

internal delegate Task<HttpResponseData> HttpHandler(HttpRequestData request, CancellationToken ct);

/// <summary>Looks at a request before its body is read (method, path, query and headers; the body is empty): a
/// response refuses it there, so nothing is buffered for a caller without the token; null lets it on to the
/// handler.</summary>
internal delegate HttpResponseData? HttpGate(HttpRequestData head);

/// <summary>A small HTTP server on 127.0.0.1 (a random free port) for her MCP tool server.</summary>
internal interface ILocalHttpServer : IAsyncDisposable
{
    int Port { get; }

    /// <summary>"HttpListener" or "TcpListener".</summary>
    string Kind { get; }
}

internal static class LocalHttp
{
    /// <summary>The largest request body taken by default (her tool calls and the settings page send a few KB, and
    /// each server sets its own, smaller limit).</summary>
    internal const int MaxBody = 16 * 1024 * 1024;

    /// <summary>Serves on 127.0.0.1: HttpListener (http.sys; a loopback address needs no URL reservation, checked
    /// without admin rights), else, when http.sys refuses (its service off, a policy), a minimal HTTP/1.1 server on a
    /// TcpListener, which is all the MCP client needs.</summary>
    /// <param name="port">The port to try first (0: any free one); when it is taken, the next ones
    /// (<paramref name="tries"/> in all), then any free one.</param>
    /// <param name="gate">Checks each request before its body is read (its token, its origin).</param>
    /// <param name="maxBody">The largest body taken; a bigger one is refused (413) without being buffered.</param>
    public static ILocalHttpServer Start(HttpHandler handler, bool tryHttpListener = true, int port = 0, int tries = 1,
        HttpGate? gate = null, int maxBody = MaxBody)
    {
        var o = new Serving(handler, gate, maxBody);
        var useHttpSys = tryHttpListener && HttpListener.IsSupported;
        if (port > 0)
        {
            for (var p = port; p < port + Math.Max(1, tries) && p <= IPEndPoint.MaxPort; p++)
            {
                // http.sys takes a prefix even when another program holds the port with a plain socket (requests
                // then go to that program): take only a port nobody holds
                if (!PortFree(p)) continue;
                if (useHttpSys)
                {
                    try
                    {
                        return new HttpListenerServer(o, p);
                    }
                    catch (HttpListenerException e) when (e.ErrorCode is 32 or 183) // taken meanwhile
                    {
                        continue;
                    }
                    catch (Exception e) when (e is HttpListenerException or PlatformNotSupportedException)
                    {
                        useHttpSys = false; // http.sys refuses: sockets from now on
                    }
                }
                try
                {
                    return new TcpServer(o, p);
                }
                catch (SocketException)
                {
                    // taken meanwhile
                }
            }
        }
        if (useHttpSys)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    return new HttpListenerServer(o, FreePort());
                }
                catch (HttpListenerException e) when (e.ErrorCode is 32 or 183) // the port was taken meanwhile
                {
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (PlatformNotSupportedException)
                {
                    break;
                }
            }
        }
        return new TcpServer(o);
    }

    /// <summary>What both servers do with a request.</summary>
    sealed record Serving(HttpHandler Handler, HttpGate? Gate, int MaxBody);

    /// <summary>A body of at most <paramref name="max"/> bytes; null (and the rest left unread) when it is bigger.</summary>
    static async Task<byte[]?> ReadBodyAsync(Stream s, int max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > max) return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Nobody holds 127.0.0.1:<paramref name="port"/> (checked with an exclusive bind, then let go).</summary>
    static bool PortFree(int port)
    {
        var l = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try
        {
            l.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            l.Stop();
        }
    }

    internal static string Reason(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        400 => "Bad Request",
        302 => "Found",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        421 => "Misdirected Request",
        _ => "Internal Server Error",
    };

    internal static async Task<HttpResponseData> Safe(HttpHandler handler, HttpRequestData req, CancellationToken ct)
    {
        try
        {
            return await handler(req, ct);
        }
        catch (Exception)
        {
            return new HttpResponseData(500);
        }
    }

    sealed class HttpListenerServer : ILocalHttpServer
    {
        readonly HttpListener _listener = new();
        readonly Serving _o;
        readonly CancellationTokenSource _stop = new();
        readonly Task _loop;

        public HttpListenerServer(Serving o, int port)
        {
            _o = o;
            Port = port;
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.IgnoreWriteExceptions = true;
            _listener.Start();
            _loop = Task.Run(AcceptAsync).Observe();
        }

        public int Port { get; }
        public string Kind => "HttpListener";

        async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    break; // stopped
                }
                Task.Run(() => ServeAsync(ctx)).Forget();
            }
        }

        async Task ServeAsync(HttpListenerContext ctx)
        {
            try
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var k in ctx.Request.Headers.AllKeys)
                    if (k is not null) headers[k] = ctx.Request.Headers[k] ?? "";
                var head = new HttpRequestData(ctx.Request.HttpMethod, ctx.Request.Url?.AbsolutePath ?? "/", headers, [],
                    ctx.Request.Url?.Query ?? "");
                // who it is and how big it is come first: nothing is buffered for a request that is refused anyway
                if (_o.Gate?.Invoke(head) is { } refused)
                {
                    await SendAsync(ctx.Response, refused);
                    return;
                }
                var body = ctx.Request.ContentLength64 > _o.MaxBody ? null
                    : await ReadBodyAsync(ctx.Request.InputStream, _o.MaxBody, _stop.Token);
                if (body is null)
                {
                    ctx.Response.StatusCode = 413;
                    ctx.Response.Close();
                    return;
                }
                await SendAsync(ctx.Response, await Safe(_o.Handler, head with { Body = body }, _stop.Token));
            }
            catch (Exception)
            {
                try
                {
                    ctx.Response.Abort();
                }
                catch (Exception)
                {
                    // gone
                }
            }
        }

        async Task SendAsync(HttpListenerResponse r, HttpResponseData res)
        {
            r.StatusCode = res.Status;
            if (res.ContentType is not null) r.ContentType = res.ContentType;
            foreach (var (k, v) in res.Headers ?? new Dictionary<string, string>()) r.Headers[k] = v;
            var body = res.Body ?? [];
            r.ContentLength64 = body.Length;
            if (body.Length > 0) await r.OutputStream.WriteAsync(body, _stop.Token);
            r.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try
            {
                _listener.Stop();
                _listener.Close();
            }
            catch (Exception)
            {
                // already down
            }
            await Settle(_loop);
        }
    }

    /// <summary>Waits up to 2 s for a server's accept loop. Not WaitAsync(..).ContinueWith(_ => { }): that leaves
    /// WaitAsync's own TimeoutException unobserved, which ends the game.</summary>
    static Task Settle(Task loop) => Background.SettleAsync(TimeSpan.FromSeconds(2), loop);

    /// <summary>HTTP/1.1 on a socket: keep-alive, Content-Length or chunked request bodies, one request at a time
    /// per connection.</summary>
    sealed class TcpServer : ILocalHttpServer
    {
        const int MaxHead = 64 * 1024;
        readonly TcpListener _listener;
        readonly Serving _o;
        readonly CancellationTokenSource _stop = new();
        readonly Task _loop;
        readonly List<TcpClient> _clients = [];

        public TcpServer(Serving o, int port = 0)
        {
            _o = o;
            _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync).Observe();
        }

        public int Port { get; }
        public string Kind => "TcpListener";

        async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient c;
                try
                {
                    c = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    break;
                }
                lock (_clients) _clients.Add(c);
                Task.Run(() => ServeAsync(c)).Forget();
            }
        }

        async Task ServeAsync(TcpClient client)
        {
            var ct = _stop.Token;
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    var r = new Reader(client.GetStream());
                    while (!ct.IsCancellationRequested)
                    {
                        var start = await r.LineAsync(ct);
                        if (start is null) return;
                        if (start.Length == 0) continue; // a stray CRLF between requests
                        var parts = start.Split(' ');
                        if (parts.Length < 3) return;
                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        var headBytes = 0;
                        while (await r.LineAsync(ct) is { Length: > 0 } h)
                        {
                            headBytes += h.Length;
                            if (headBytes > MaxHead) return;
                            var colon = h.IndexOf(':');
                            if (colon > 0) headers[h[..colon].Trim()] = h[(colon + 1)..].Trim();
                        }
                        var path = parts[1];
                        var query = "";
                        var q = path.IndexOf('?');
                        if (q >= 0)
                        {
                            query = path[q..];
                            path = path[..q];
                        }
                        var head = new HttpRequestData(parts[0], path, headers, [], query);
                        var close = parts[2] == "HTTP/1.0"
                                    || (headers.TryGetValue("Connection", out var conn) && conn.Equals("close", StringComparison.OrdinalIgnoreCase));
                        // who it is comes before the body: nothing is buffered for a request that is refused anyway
                        // (and the connection closes, its body unread)
                        if (_o.Gate?.Invoke(head) is { } refused)
                        {
                            await WriteAsync(client, refused, close: true, ct);
                            return;
                        }
                        byte[] body;
                        if (headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                        {
                            using var ms = new MemoryStream();
                            while (true)
                            {
                                var sizeLine = await r.LineAsync(ct) ?? throw new IOException("closed in a chunk");
                                var size = Convert.ToInt32(sizeLine.Split(';')[0].Trim(), 16);
                                if (size == 0) break;
                                if (size < 0 || ms.Length + size > _o.MaxBody)
                                {
                                    await WriteAsync(client, new HttpResponseData(413), close: true, ct);
                                    return;
                                }
                                ms.Write(await r.BytesAsync(size, ct));
                                await r.LineAsync(ct);
                            }
                            while (await r.LineAsync(ct) is { Length: > 0 })
                            {
                                // trailers
                            }
                            body = ms.ToArray();
                        }
                        else
                        {
                            var len = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var n) ? n : 0;
                            if (len < 0 || len > _o.MaxBody)
                            {
                                await WriteAsync(client, new HttpResponseData(413), close: true, ct);
                                return;
                            }
                            body = len > 0 ? await r.BytesAsync(len, ct) : [];
                        }
                        var res = await Safe(_o.Handler, head with { Body = body }, ct);
                        await WriteAsync(client, res, close, ct);
                        if (close) return;
                    }
                }
            }
            catch (Exception)
            {
                // the client went away, or a request it could not have meant
            }
            finally
            {
                lock (_clients) _clients.Remove(client);
            }
        }

        static async Task WriteAsync(TcpClient client, HttpResponseData res, bool close, CancellationToken ct)
        {
            var head = new StringBuilder($"HTTP/1.1 {res.Status} {Reason(res.Status)}\r\n");
            if (res.ContentType is not null) head.Append($"Content-Type: {res.ContentType}\r\n");
            foreach (var (k, v) in res.Headers ?? new Dictionary<string, string>()) head.Append($"{k}: {v}\r\n");
            var payload = res.Body ?? [];
            head.Append($"Content-Length: {payload.Length}\r\n");
            head.Append(close ? "Connection: close\r\n\r\n" : "Connection: keep-alive\r\n\r\n");
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct);
            if (payload.Length > 0) await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_clients)
            {
                foreach (var c in _clients) c.Dispose();
                _clients.Clear();
            }
            await Settle(_loop);
        }

        sealed class Reader(Stream s)
        {
            byte[] _buf = new byte[8192];
            int _start, _end;

            async Task<bool> FillAsync(CancellationToken ct)
            {
                if (_start > 0)
                {
                    Buffer.BlockCopy(_buf, _start, _buf, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                }
                if (_end == _buf.Length) Array.Resize(ref _buf, _buf.Length * 2);
                var n = await s.ReadAsync(_buf.AsMemory(_end), ct);
                _end += n;
                return n > 0;
            }

            /// <summary>One line without its CRLF, or null at the end of the stream.</summary>
            public async Task<string?> LineAsync(CancellationToken ct)
            {
                while (true)
                {
                    var i = Array.IndexOf(_buf, (byte)'\n', _start, _end - _start);
                    if (i >= 0)
                    {
                        var line = Encoding.Latin1.GetString(_buf, _start, i - _start).TrimEnd('\r');
                        _start = i + 1;
                        return line;
                    }
                    if (_end - _start > MaxHead) throw new IOException("line too long");
                    if (!await FillAsync(ct)) return null;
                }
            }

            public async Task<byte[]> BytesAsync(int n, CancellationToken ct)
            {
                while (_end - _start < n)
                    if (!await FillAsync(ct)) throw new IOException("closed in a body");
                var o = _buf.AsSpan(_start, n).ToArray();
                _start += n;
                return o;
            }
        }
    }
}
