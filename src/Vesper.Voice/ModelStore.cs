using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Vesper.Companion.Speech;

namespace Vesper.Voice;

/// <summary>Why a model could not be downloaded, in words for the HUD and the settings page.</summary>
public sealed class ModelDownloadException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Downloads models into the models folder (<c>%LOCALAPPDATA%\se2-vesper\models</c>, or <c>SE2_VESPER_MODELS</c>).
/// <list type="bullet">
/// <item>A model is never half-present: files go to <c>&lt;folder&gt;.partial\&lt;file&gt;.part</c>, each is renamed
/// once its size and sha256 match, and the folder becomes <c>&lt;folder&gt;</c> (one rename) when all are there.</item>
/// <item>Resumable: a cut download continues from the bytes on disk (HTTP Range), in this run (a few retries) or the
/// next.</item>
/// <item>One download per model at a time, across processes too (the CLI and the game can both ask).</item>
/// <item>Only a verified model reaches sherpa-onnx, which ends the whole process (the game) on one it cannot read.
/// A verified download's files are remembered by path, size and write time; a file that changed since (or a copy
/// from before that record) is hashed again before use, and a damaged one fetched again.</item>
/// </list>
/// </summary>
internal sealed class ModelStore
{
    const int Attempts = 4;
    const long FreeSpaceMargin = 64L << 20;
    static readonly TimeSpan ReportEvery = TimeSpan.FromMilliseconds(100);

    readonly HttpClient _http;
    readonly string _baseUrl;
    readonly TimeSpan _stall;
    readonly Func<TimeSpan, CancellationToken, Task> _delay;
    readonly ConcurrentDictionary<string, SemaphoreSlim> _busy = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="root">The models folder; default <see cref="DefaultRoot"/>.</param>
    /// <param name="handler">HTTP handler (tests use a fake server).</param>
    /// <param name="baseUrl">Where the repositories are; default HF_ENDPOINT or https://huggingface.co.</param>
    /// <param name="stall">Give up on a connection that sends nothing for this long (then retry).</param>
    /// <param name="delay">Waits between retries (tests skip them).</param>
    public ModelStore(string? root = null, HttpMessageHandler? handler = null, string? baseUrl = null,
        TimeSpan? stall = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Root = Path.GetFullPath(root ?? DefaultRoot());
        _baseUrl = (baseUrl ?? Environment.GetEnvironmentVariable("HF_ENDPOINT") ?? "https://huggingface.co").TrimEnd('/');
        _stall = stall ?? TimeSpan.FromSeconds(30);
        _delay = delay ?? Task.Delay;
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan, // big files: the stall timeout below watches progress instead
        };
        var version = typeof(ModelStore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "0";
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("se2-vesper", version));
    }

    public string Root { get; }

    /// <summary>%LOCALAPPDATA%\se2-vesper\models (the folder earlier versions used too), or SE2_VESPER_MODELS.</summary>
    public static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable("SE2_VESPER_MODELS");
        if (!string.IsNullOrEmpty(env))
            return env;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local))
            local = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(local, "se2-vesper", "models");
    }

    /// <summary>All files there with their exact sizes (downloaded; whether still intact is
    /// <see cref="EnsureAsync"/>'s check).</summary>
    public bool IsReady(ModelSpec m)
    {
        var dir = m.PathOf(Root);
        return Directory.Exists(dir) && m.Files.All(f => SizeOf(Path.Combine(dir, f.Name)) == f.Size);
    }

    /// <summary>Downloaded, and every file as it was when its sha256 was checked: no need to read 650 MB again.</summary>
    bool Verified(ModelSpec m) => IsReady(m) && Remembered(m, StampOf(m, m.PathOf(Root)));

    /// <summary>Downloads the model unless it is there and intact; returns its folder.</summary>
    public async Task<string> EnsureAsync(ModelSpec m, IProgress<ModelProgress>? progress, CancellationToken ct)
    {
        var dir = m.PathOf(Root);
        if (Verified(m))
            return dir;
        var busy = _busy.GetOrAdd(m.Folder, _ => new SemaphoreSlim(1, 1));
        await busy.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Verified(m))
                return dir;
            Directory.CreateDirectory(Root);
            using (await LockAsync(m, progress, ct).ConfigureAwait(false))
            {
                if (IsReady(m))
                {
                    var stamp = StampOf(m, dir);
                    if (Remembered(m, stamp))
                        return dir;
                    // Changed since it was verified (or downloaded before the record was kept): hashed again, since
                    // sherpa-onnx ends the process on a model it cannot read. Damaged files are fetched again below.
                    progress?.Report(new ModelProgress(m.Label, ModelStage.Verify, m.TotalBytes, m.TotalBytes));
                    var damaged = await DamagedAsync(m, dir, ct).ConfigureAwait(false);
                    if (damaged.Count == 0)
                    {
                        Remember(m, stamp);
                        return dir;
                    }
                    foreach (var f in damaged)
                        File.Delete(Path.Combine(dir, f.Name));
                }
                await DownloadAsync(m, progress, ct).ConfigureAwait(false);
            }
            return dir;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var error = Explain(m, e);
            progress?.Report(new ModelProgress(m.Label, ModelStage.Failed, Error: error));
            throw new ModelDownloadException(error, e);
        }
        finally
        {
            busy.Release();
        }
    }

    async Task DownloadAsync(ModelSpec m, IProgress<ModelProgress>? progress, CancellationToken ct)
    {
        var dir = m.PathOf(Root);
        var partial = dir + ".partial";
        Directory.CreateDirectory(partial);
        Salvage(m, dir, partial);

        long have = m.Files.Sum(f => Math.Min(f.Size, Math.Max(SizeOf(Path.Combine(partial, f.Name)),
            SizeOf(Path.Combine(partial, f.Name + ".part")))));
        CheckFreeSpace(m, m.TotalBytes - have);

        var meter = new Meter(m, progress, have);
        meter.Report(force: true);
        foreach (var f in m.Files)
        {
            var done = Path.Combine(partial, f.Name);
            if (SizeOf(done) == f.Size)
                continue; // verified when it was renamed from .part
            if (File.Exists(done))
                File.Delete(done);
            var part = done + ".part";
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await FetchAsync(m, f, part, meter, ct).ConfigureAwait(false);
                    break;
                }
                catch (Exception e) when (attempt < Attempts && Transient(e, ct))
                {
                    meter.Rewind(m.Files.Sum(x => Math.Min(x.Size, Math.Max(SizeOf(Path.Combine(partial, x.Name)),
                        SizeOf(Path.Combine(partial, x.Name + ".part"))))));
                    await _delay(TimeSpan.FromSeconds(attempt * 2), ct).ConfigureAwait(false);
                }
            }
            File.Move(part, done, overwrite: true);
        }

        progress?.Report(new ModelProgress(m.Label, ModelStage.Verify, m.TotalBytes, m.TotalBytes));
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true); // only an incomplete one gets here, its files were salvaged
        Directory.Move(partial, dir);
        Remember(m, StampOf(m, dir)); // every file's sha256 was checked on the way in: as they are now, they are good
    }

    /// <summary>One file into <paramref name="part"/>, resuming from what is there; checks size and sha256.</summary>
    async Task FetchAsync(ModelSpec m, ModelFile f, string part, Meter meter, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long have = SizeOf(part);
        if (have > f.Size)
        {
            File.Delete(part);
            have = 0;
        }
        if (have > 0)
            await HashFileAsync(part, sha, ct).ConfigureAwait(false);

        if (have < f.Size)
        {
            var url = $"{_baseUrl}/{m.Repo}/resolve/{m.Revision}/{Uri.EscapeDataString(f.Name)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (have > 0)
                request.Headers.Range = new RangeHeaderValue(have, null);
            using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headers.CancelAfter(TimeSpan.FromSeconds(60));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token)
                .ConfigureAwait(false);
            if (have > 0 && response.StatusCode == HttpStatusCode.OK)
            {
                // The server ignored the range: start over.
                meter.Add(-have);
                have = 0;
                sha.GetHashAndReset();
            }
            else if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                File.Delete(part);
                throw new IOException($"{f.Name}: the server has no bytes after {have}; starting over");
            }
            response.EnsureSuccessStatusCode();

            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var file = new FileStream(part, have == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write,
                FileShare.Read, 1 << 16, FileOptions.Asynchronous);
            var buffer = new byte[1 << 16];
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (have < f.Size)
            {
                stall.CancelAfter(_stall);
                int n;
                try
                {
                    n = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"{f.Name}: no data for {_stall.TotalSeconds:0} s");
                }
                if (n == 0)
                    break;
                n = (int)Math.Min(n, f.Size - have);
                await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                sha.AppendData(buffer, 0, n);
                have += n;
                meter.Add(n);
            }
            await file.FlushAsync(ct).ConfigureAwait(false);
        }

        if (have != f.Size)
            throw new IOException($"{f.Name}: the download ended after {have:N0} of {f.Size:N0} bytes");
        var hex = Convert.ToHexStringLower(sha.GetHashAndReset());
        if (hex != f.Sha256)
        {
            File.Delete(part);
            throw new InvalidDataException($"{f.Name}: the downloaded file is damaged (sha256 {hex}, expected {f.Sha256})");
        }
    }

    /// <summary>
    /// Checks that <paramref name="dir"/> (a folder the player named, settings <c>stt_path</c>) holds exactly this
    /// model's files: names, sizes and sha256. sherpa-onnx ends the whole process (<c>exit(-1)</c>) on a model it
    /// cannot read, and inside the game that would close the game, so only a verified copy of the pinned model is
    /// ever handed to it. Hashing ~650 MB takes a few seconds, so a match is remembered in a marker next to the
    /// models (keyed by each file's path, size and write time) and rechecked only when a file changes.
    /// </summary>
    public async Task VerifyCopyAsync(ModelSpec m, string dir, CancellationToken ct)
    {
        if (!Directory.Exists(dir))
            throw new DirectoryNotFoundException($"the model folder {dir} does not exist");
        foreach (var f in m.Files)
        {
            long size = SizeOf(Path.Combine(dir, f.Name));
            if (size != f.Size)
                throw new InvalidDataException(size < 0
                    ? $"{dir} is not a copy of the {m.Label} model: {f.Name} is missing"
                    : $"{dir} is not a copy of the {m.Label} model: {f.Name} is {size:N0} bytes, expected {f.Size:N0}");
        }
        var stamp = StampOf(m, dir);
        if (Remembered(m, stamp))
            return;
        if ((await DamagedAsync(m, dir, ct).ConfigureAwait(false)).FirstOrDefault() is { } bad)
            throw new InvalidDataException(
                $"{dir} is not a copy of the {m.Label} model: {bad.Name} differs from the one Vesper uses");
        Remember(m, stamp);
    }

    /// <summary>The files in <paramref name="dir"/> whose sha256 is not the model's (empty: all intact).</summary>
    static async Task<List<ModelFile>> DamagedAsync(ModelSpec m, string dir, CancellationToken ct)
    {
        var damaged = new List<ModelFile>();
        foreach (var f in m.Files)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await HashFileAsync(Path.Combine(dir, f.Name), sha, ct).ConfigureAwait(false);
            if (Convert.ToHexStringLower(sha.GetHashAndReset()) != f.Sha256)
                damaged.Add(f);
        }
        return damaged;
    }

    /// <summary>The verified sets of files, one per entry: each file's path, size and write time. A copy whose stamp
    /// is there is as it was when it was hashed, so it is not read again; any change to a file changes its stamp.</summary>
    string Marker(ModelSpec m) => Path.Combine(Root, $"{m.Folder}.verified-copies.txt");

    static string StampOf(ModelSpec m, string dir) => string.Join("\n", m.Files.Select(f =>
    {
        var info = new FileInfo(Path.Combine(dir, f.Name));
        return info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : "";
    }));

    bool Remembered(ModelSpec m, string stamp)
    {
        try
        {
            var marker = Marker(m);
            return File.Exists(marker) && File.ReadAllText(marker).Split("\n\n").Contains(stamp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // an unreadable marker only costs a re-hash
        }
    }

    void Remember(ModelSpec m, string stamp)
    {
        try
        {
            Directory.CreateDirectory(Root);
            File.AppendAllText(Marker(m), stamp + "\n\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // verified anyway; the next start hashes again
        }
    }

    static async Task HashFileAsync(string path, IncrementalHash sha, CancellationToken ct)
    {
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1 << 16];
        int n;
        while ((n = await s.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            sha.AppendData(buffer, 0, n);
    }

    /// <summary>An incomplete final folder (a file deleted by hand, say): its files become .part files of the new
    /// download, so whatever is right in them is kept (resume re-hashes them) and the rest is fetched.</summary>
    static void Salvage(ModelSpec m, string dir, string partial)
    {
        if (!Directory.Exists(dir))
            return;
        foreach (var f in m.Files)
        {
            var from = Path.Combine(dir, f.Name);
            var to = Path.Combine(partial, f.Name + ".part");
            if (SizeOf(from) is > 0 and var size && size <= f.Size && SizeOf(to) < size
                && !File.Exists(Path.Combine(partial, f.Name)))
                File.Move(from, to, overwrite: true);
        }
    }

    void CheckFreeSpace(ModelSpec m, long needed)
    {
        if (needed <= 0)
            return;
        long free;
        try
        {
            free = new DriveInfo(Path.GetPathRoot(Root)!).AvailableFreeSpace;
        }
        catch (Exception)
        {
            return; // a network path or similar: find out when writing
        }
        if (free < needed + FreeSpaceMargin)
            throw new IOException(DiskFull(m, needed, free));
    }

    string DiskFull(ModelSpec m, long needed, long? free = null) =>
        $"not enough disk space: the {m.Label} model needs {Mb(needed)} more in {Root}"
        + (free is { } f ? $" ({Mb(f)} free)" : "");

    /// <summary>A cross-process lock (a file opened without sharing, deleted on close). While another process holds
    /// it, reports the bytes it has so far.</summary>
    async Task<IDisposable> LockAsync(ModelSpec m, IProgress<ModelProgress>? progress, CancellationToken ct)
    {
        var path = m.PathOf(Root) + ".lock";
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                    FileOptions.DeleteOnClose);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var partial = m.PathOf(Root) + ".partial";
                var bytes = m.Files.Sum(f => Math.Max(SizeOf(Path.Combine(partial, f.Name)),
                    SizeOf(Path.Combine(partial, f.Name + ".part"))));
                progress?.Report(new ModelProgress(m.Label, ModelStage.Download, bytes, m.TotalBytes));
                await _delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
    }

    static bool Transient(Exception e, CancellationToken ct) => !ct.IsCancellationRequested && e switch
    {
        HttpRequestException h => h.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or >= HttpStatusCode.InternalServerError,
        IOException io => !IsDiskFull(io),
        TimeoutException or InvalidDataException => true,
        OperationCanceledException => true, // the response headers did not come in time
        _ => false,
    };

    static bool IsDiskFull(Exception e) =>
        e is IOException && (e.HResult & 0xFFFF) is 0x70 /* ERROR_DISK_FULL */ or 0x27 /* ERROR_HANDLE_DISK_FULL */;

    string Explain(ModelSpec m, Exception e)
    {
        var host = Uri.TryCreate(_baseUrl, UriKind.Absolute, out var u) ? u.Host : _baseUrl;
        var what = $"the {m.Label} model ({Mb(m.TotalBytes)})";
        return e switch
        {
            _ when IsDiskFull(e) => DiskFull(m, m.TotalBytes),
            HttpRequestException { StatusCode: { } code } =>
                $"could not download {what}: {host} answered {(int)code} {code}",
            HttpRequestException h when h.InnerException is SocketException || h.HttpRequestError is
                    HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError =>
                $"could not download {what}: no connection to {host} (offline?). It resumes where it stopped next time",
            OperationCanceledException or TimeoutException =>
                $"could not download {what}: {host} stopped sending. It resumes where it stopped next time",
            UnauthorizedAccessException => $"could not write {what} to {Root}: {e.Message}",
            _ => $"could not download {what}: {e.Message}",
        };
    }

    static string Mb(long bytes) => $"{Math.Ceiling(bytes / 1048576.0):0} MB";

    static long SizeOf(string path)
    {
        var fi = new FileInfo(path);
        return fi.Exists ? fi.Length : -1;
    }

    /// <summary>Byte counting for progress, reported at most every 100 ms.</summary>
    sealed class Meter(ModelSpec m, IProgress<ModelProgress>? progress, long done)
    {
        long _done = done;
        long _last = Environment.TickCount64 - 1000;

        public void Add(long n)
        {
            _done += n;
            Report();
        }

        public void Rewind(long done)
        {
            _done = done;
            Report(force: true);
        }

        public void Report(bool force = false)
        {
            if (progress == null)
                return;
            var now = Environment.TickCount64;
            if (!force && now - _last < ReportEvery.TotalMilliseconds && _done < m.TotalBytes)
                return;
            _last = now;
            progress.Report(new ModelProgress(m.Label, ModelStage.Download, Math.Max(0, _done), m.TotalBytes));
        }
    }
}
