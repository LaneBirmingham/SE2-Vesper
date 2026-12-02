using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Vesper.Core.Json;

namespace Vesper.Core.Link;

// Client for the Vesper Link plugin's named pipe (Python: link/client.py).
//
// The plugin (SE2Vesper/ in this repo, loaded by the game) serves line-delimited JSON on \\.\pipe\se2-vesper-link,
// readable only by the current Windows user:
//
//     -> {"id": 1, "method": "grids.list", "params": {"radius": 5000}}
//     <- {"id": 1, "ok": true, "result": {...}}       or   {"id": 1, "ok": false, "error": "..."}
//
// Requests that touch the game run on the game's simulation thread at the next tick; the plugin answers within about
// 5 s or says why not (no world loaded, game paused...).

/// <summary>The plugin answered with an error, or could not be reached (Python: <c>LinkError</c>).</summary>
public class LinkException(string message) : Exception(message);

/// <summary>The plugin could not be reached (Python: <c>NotConnected</c>).</summary>
public sealed class LinkNotConnectedException(string message) : LinkException(message);

/// <summary>One request line out, one reply line back.</summary>
public interface ILinkTransport : IDisposable
{
    /// <summary>Sends <paramref name="line"/> (no newline) and returns the reply line. <paramref name="timeout"/>
    /// null waits as long as the plugin takes.</summary>
    string Request(string line, TimeSpan? timeout);
}

/// <summary>
/// A connection to the plugin's named pipe (Windows). Pipe names are shared by every account on the PC, so a server
/// that is not the plugin could be first to take the name: the client lets it only identify the caller, never act as
/// them (<c>SECURITY_IDENTIFICATION</c>), and talks to it only when the pipe belongs to this user (the plugin makes
/// its pipe for the current user only), else it refuses.
/// </summary>
public sealed class PipeTransport : ILinkTransport
{
    public const string PipeName = "se2-vesper-link";

    readonly NamedPipeClientStream _pipe;
    readonly byte[] _chunk = new byte[65536];
    readonly MemoryStream _buf = new();

    public static string PipePath(string name = PipeName) => $@"\\.\pipe\{name}";

    /// <summary>The pipe named by <c>SE2_VESPER_PIPE</c>, else <see cref="PipeName"/>.</summary>
    public static string ConfiguredName() =>
        Environment.GetEnvironmentVariable("SE2_VESPER_PIPE") is { Length: > 0 } n ? n : PipeName;

    public PipeTransport(string? name = null, TimeSpan? connectTimeout = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new LinkNotConnectedException("Vesper Link talks over a Windows named pipe; run vesper on the PC that runs the game");
        var path = PipePath(name ?? ConfiguredName());
        var deadline = DateTime.UtcNow + (connectTimeout ?? TimeSpan.FromSeconds(3));
        SafeFileHandle h;
        while (true)
        {
            h = CreateFileW(path, GenericRead | GenericWrite, 0, IntPtr.Zero, OpenExisting,
                FileFlagOverlapped | SecuritySqosPresent | SecurityIdentification, IntPtr.Zero);
            if (!h.IsInvalid) break;
            int err = Marshal.GetLastPInvokeError();
            h.Dispose();
            if (err is ErrorFileNotFound or ErrorPathNotFound)
                throw new LinkNotConnectedException("Vesper Link is not running: start the game with the plugin enabled " +
                                                    "(`vesper link status` explains what is missing)");
            // Every server instance is serving someone (ERROR_PIPE_BUSY), or a refusal: retried until the deadline,
            // like the Python client.
            if (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
                continue;
            }
            throw new LinkNotConnectedException($"cannot open the Vesper Link pipe (busy or refused): {OsError(err, path)}");
        }
        _pipe = new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, new SafePipeHandle(h.DangerousGetHandle(), true));
        h.SetHandleAsInvalid(); // the pipe stream owns it now
        SecurityIdentifier? owner = null;
        try
        {
            owner = _pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch (SystemException)
        {
            // unreadable: not one of ours
        }
        if (!TrustedOwner(owner))
        {
            _pipe.Dispose();
            throw new LinkNotConnectedException($"the pipe {path} belongs to another account ({owner?.Value ?? "unknown"}), " +
                                                "not to the game's Vesper Link: not talking to it");
        }
    }

    /// <summary>A pipe owner the client talks to: this user (the plugin's pipe is made for the current user only; its
    /// owner is the user, or the Administrators group when the game runs elevated). Another account's pipe could be
    /// someone squatting the name to read what the CLI sends.</summary>
    [SupportedOSPlatform("windows")]
    internal static bool TrustedOwner(SecurityIdentifier? owner)
    {
        if (owner is null) return false;
        using var me = WindowsIdentity.GetCurrent();
        return owner == me.User || owner == me.Owner || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
    }

    // The text of the OSError Python's open() raises for this error code (the C runtime's errno and message).
    static string OsError(int winError, string path)
    {
        var (errno, text) = winError switch
        {
            5 => (13, "Permission denied"),
            _ => (22, "Invalid argument"),
        };
        return $"[Errno {errno}] {text}: {PyJson.ReprString(path)}";
    }

    public string Request(string line, TimeSpan? timeout)
    {
        using var cts = timeout is { } t ? new CancellationTokenSource(t) : null;
        var ct = cts?.Token ?? CancellationToken.None;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            _pipe.WriteAsync(bytes, ct).AsTask().GetAwaiter().GetResult();
            while (true)
            {
                var data = _buf.GetBuffer().AsSpan(0, (int)_buf.Length);
                int nl = data.IndexOf((byte)'\n');
                if (nl >= 0)
                {
                    var reply = Encoding.UTF8.GetString(data[..nl]);
                    var rest = data[(nl + 1)..].ToArray();
                    _buf.SetLength(0);
                    _buf.Write(rest);
                    return reply;
                }
                int n = _pipe.ReadAsync(_chunk, ct).AsTask().GetAwaiter().GetResult();
                if (n == 0) throw new LinkNotConnectedException("Vesper Link closed the connection (the game exited?)");
                _buf.Write(_chunk, 0, n);
            }
        }
        catch (OperationCanceledException) when (cts?.IsCancellationRequested == true)
        {
            throw new LinkException($"Vesper Link did not answer within {timeout!.Value.TotalSeconds:0.#} s");
        }
        catch (IOException e)
        {
            throw new LinkNotConnectedException($"Vesper Link closed the connection (the game exited?): {e.Message}");
        }
    }

    public void Dispose()
    {
        try
        {
            _pipe.Dispose();
        }
        catch (IOException)
        {
        }
    }

    const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, OpenExisting = 3, FileFlagOverlapped = 0x40000000;
    // The server may learn who the client is, never act as the client (the default would let it impersonate).
    const uint SecuritySqosPresent = 0x00100000, SecurityIdentification = 0x00010000;
    const int ErrorFileNotFound = 2, ErrorPathNotFound = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation,
        uint flags, IntPtr template);
}

/// <summary>
/// Calls methods on the plugin: <c>client.Call("grids.list", ("radius", 5000))</c>. Values in and out are what
/// <see cref="PyJson"/> handles (<see cref="JsonDict"/>, lists, strings, numbers...), so replies print exactly as the
/// Python version prints them. One connection, opened at the first call; not thread-safe (open one per caller).
/// </summary>
public sealed class LinkClient(ILinkTransport? transport = null) : IDisposable
{
    ILinkTransport? _transport = transport;
    long _ids;

    /// <summary>Opens the pipe (the default transport); tests hand in their own.</summary>
    public Func<ILinkTransport> Connect { get; init; } = () => new PipeTransport();

    ILinkTransport T() => _transport ??= Connect();

    /// <summary>Calls <paramref name="method"/>; parameters whose value is null are left out (Python's None).
    /// Returns the reply's <c>result</c>; throws <see cref="LinkException"/> with the plugin's error.</summary>
    public object? Call(string method, IEnumerable<KeyValuePair<string, object?>>? parameters = null, TimeSpan? timeout = null)
    {
        var p = new JsonDict();
        foreach (var (k, v) in parameters ?? [])
            if (v is not null) p[k] = v;
        var line = PyJson.Dumps(new JsonDict { ["id"] = Interlocked.Increment(ref _ids), ["method"] = method, ["params"] = p });
        var raw = T().Request(line, timeout);
        object? reply;
        try
        {
            reply = PyJson.Loads(raw);
        }
        catch (PyJsonDecodeException e)
        {
            throw new LinkException($"bad reply from Vesper Link: {e.Message}");
        }
        var r = reply as JsonDict ?? throw new LinkException($"bad reply from Vesper Link: {raw}");
        if (!(r.TryGetValue("ok", out var ok) && Truthy(ok)))
        {
            var err = r.TryGetValue("error", out var e) && Truthy(e) ? e : null;
            throw new LinkException(err switch
            {
                null => "unknown error",
                string s => s,
                _ => PyJson.Dumps(err),
            });
        }
        return r.TryGetValue("result", out var result) ? result : null;
    }

    static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        long l => l != 0,
        double d => d != 0,
        System.Collections.ICollection c => c.Count > 0,
        _ => true,
    };

    public object? Call(string method, params (string Key, object? Value)[] parameters) =>
        Call(method, parameters.Select(x => new KeyValuePair<string, object?>(x.Key, x.Value)));

    public void Dispose()
    {
        _transport?.Dispose();
        _transport = null;
    }
}
