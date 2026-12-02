using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Vesper.Companion.Speech;

namespace Vesper.Voice.Tests;

/// <summary>Downloads against an in-memory server: resume, verification, atomicity, errors, progress, cancel.</summary>
public sealed class ModelStoreTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "vesper-models-" + Guid.NewGuid().ToString("N"));
    readonly FakeServer _server = new();
    readonly ModelSpec _model;

    public ModelStoreTests()
    {
        var rnd = new Random(7);
        var files = new List<ModelFile>();
        foreach (var (name, size) in new[] { ("model.onnx", 300_000), ("tokens.txt", 1234), ("voices.bin", 70_000) })
        {
            var bytes = new byte[size];
            rnd.NextBytes(bytes);
            _server.Files[$"/org/repo/resolve/rev1/{name}"] = bytes;
            files.Add(new ModelFile(name, size, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }
        _model = new ModelSpec("voice", "test-model", "org/repo", "rev1", [.. files]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    ModelStore Store() => new(_root, _server, "https://models.test", TimeSpan.FromSeconds(5), (_, _) => Task.CompletedTask);

    string Final => Path.Combine(_root, "test-model");

    string CopyOfModel(Func<string, byte[], byte[]>? change = null)
    {
        var dir = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(dir);
        foreach (var f in _model.Files)
        {
            var bytes = _server.Files[$"/org/repo/resolve/rev1/{f.Name}"];
            File.WriteAllBytes(Path.Combine(dir, f.Name), change?.Invoke(f.Name, bytes) ?? bytes);
        }
        return dir;
    }

    [Fact]
    public async Task A_verified_copy_elsewhere_is_accepted_and_remembered()
    {
        var dir = CopyOfModel();
        await Store().VerifyCopyAsync(_model, dir, CancellationToken.None);
        Assert.Contains(Path.Combine(dir, "model.onnx"), File.ReadAllText(Path.Combine(_root, "test-model.verified-copies.txt")));
        await Store().VerifyCopyAsync(_model, dir, CancellationToken.None); // from the marker this time
    }

    [Fact]
    public async Task A_folder_that_is_not_the_pinned_model_never_reaches_sherpa()
    {
        // Same size, one byte different: a model sherpa-onnx might choke on (it exits the process).
        var dir = CopyOfModel((name, b) => name == "tokens.txt" ? [.. b[..^1], (byte)(b[^1] ^ 1)] : b);
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => Store().VerifyCopyAsync(_model, dir, CancellationToken.None));
        Assert.Contains("tokens.txt", e.Message);

        File.Delete(Path.Combine(dir, "voices.bin"));
        e = await Assert.ThrowsAsync<InvalidDataException>(() => Store().VerifyCopyAsync(_model, dir, CancellationToken.None));
        Assert.Contains("voices.bin is missing", e.Message);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => Store().VerifyCopyAsync(_model, Path.Combine(_root, "nope"), CancellationToken.None));
    }


    void AssertComplete()
    {
        Assert.True(Store().IsReady(_model));
        foreach (var f in _model.Files)
            Assert.Equal(_server.Files[$"/org/repo/resolve/rev1/{f.Name}"], File.ReadAllBytes(Path.Combine(Final, f.Name)));
        Assert.False(Directory.Exists(Final + ".partial"));
        Assert.False(File.Exists(Final + ".lock"));
    }

    [Fact]
    public async Task Downloads_verifies_and_reports_progress()
    {
        var reports = new ConcurrentQueue<ModelProgress>();
        var dir = await Store().EnsureAsync(_model, new SyncProgress(reports.Enqueue), CancellationToken.None);
        Assert.Equal(Final, dir);
        AssertComplete();
        var downloads = reports.Where(r => r.Stage == ModelStage.Download).ToList();
        Assert.All(downloads, r => Assert.Equal(_model.TotalBytes, r.Total));
        Assert.Equal(downloads.Select(r => r.Done).Order(), downloads.Select(r => r.Done));
        Assert.Equal(_model.TotalBytes, downloads[^1].Done);
        Assert.Equal(ModelStage.Verify, reports.Last().Stage);
        Assert.All(reports, r => Assert.Equal("voice", r.Model));

        // ready: no network at all the second time
        _server.Requests.Clear();
        await Store().EnsureAsync(_model, null, CancellationToken.None);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task A_cut_connection_resumes_where_it_stopped()
    {
        _server.CutAfter = 100_000; // the first response for each file dies after 100 kB
        await Store().EnsureAsync(_model, null, CancellationToken.None);
        AssertComplete();
        Assert.Contains(_server.Requests, r => r.Path.EndsWith("model.onnx") && r.From == 100_000);
    }

    [Fact]
    public async Task A_server_ignoring_the_range_starts_the_file_over()
    {
        _server.CutAfter = 50_000;
        _server.IgnoreRange = true;
        await Store().EnsureAsync(_model, null, CancellationToken.None);
        AssertComplete();
    }

    [Fact]
    public async Task Cancelled_downloads_keep_their_bytes_for_next_time_and_are_never_half_present()
    {
        using var cts = new CancellationTokenSource();
        _server.OnBytes = sent =>
        {
            Assert.False(Directory.Exists(Final)); // the model folder appears only when complete
            if (sent > 150_000)
                cts.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store().EnsureAsync(_model, null, cts.Token));
        Assert.False(Store().IsReady(_model));
        Assert.False(Directory.Exists(Final));
        var part = new FileInfo(Path.Combine(Final + ".partial", "model.onnx.part"));
        Assert.True(part.Exists && part.Length > 0);

        _server.OnBytes = null;
        _server.Requests.Clear();
        await Store().EnsureAsync(_model, null, CancellationToken.None);
        AssertComplete();
        Assert.True(_server.Requests.First(r => r.Path.EndsWith("model.onnx")).From > 0);
    }

    [Fact]
    public async Task A_damaged_file_is_fetched_again_and_then_reported()
    {
        _server.Corrupt = 1; // first copy of each file is damaged
        await Store().EnsureAsync(_model, null, CancellationToken.None);
        AssertComplete();

        Directory.Delete(Final, true);
        _server.Corrupt = int.MaxValue;
        var reports = new ConcurrentQueue<ModelProgress>();
        var e = await Assert.ThrowsAsync<ModelDownloadException>(() =>
            Store().EnsureAsync(_model, new SyncProgress(reports.Enqueue), CancellationToken.None));
        Assert.Contains("damaged", e.Message);
        Assert.Equal(ModelStage.Failed, reports.Last().Stage);
        Assert.Equal(e.Message, reports.Last().Error);
    }

    [Fact]
    public async Task Offline_says_so()
    {
        _server.Offline = true;
        var e = await Assert.ThrowsAsync<ModelDownloadException>(() => Store().EnsureAsync(_model, null, CancellationToken.None));
        Assert.Contains("no connection to models.test", e.Message);
        Assert.Contains("resumes", e.Message);
    }

    [Fact]
    public async Task Http_errors_say_what_the_server_answered()
    {
        _server.Status = HttpStatusCode.NotFound;
        var e = await Assert.ThrowsAsync<ModelDownloadException>(() => Store().EnsureAsync(_model, null, CancellationToken.None));
        Assert.Contains("404", e.Message);
        Assert.Single(_server.Requests); // not worth retrying
    }

    [Fact]
    public async Task A_full_disk_says_so()
    {
        _server.DiskFull = true;
        var e = await Assert.ThrowsAsync<ModelDownloadException>(() => Store().EnsureAsync(_model, null, CancellationToken.None));
        Assert.Contains("not enough disk space", e.Message);
    }

    [Fact]
    public async Task Two_callers_share_one_download()
    {
        var store = Store();
        await Task.WhenAll(store.EnsureAsync(_model, null, CancellationToken.None),
            store.EnsureAsync(_model, null, CancellationToken.None));
        AssertComplete();
        Assert.Equal(_model.Files.Length, _server.Requests.Count);
    }

    [Fact]
    public async Task A_file_deleted_by_hand_is_fetched_again_keeping_the_rest()
    {
        await Store().EnsureAsync(_model, null, CancellationToken.None);
        File.Delete(Path.Combine(Final, "voices.bin"));
        Assert.False(Store().IsReady(_model));
        _server.Requests.Clear();
        await Store().EnsureAsync(_model, null, CancellationToken.None);
        AssertComplete();
        Assert.Equal(["/org/repo/resolve/rev1/voices.bin"], _server.Requests.Where(r => r.From == 0).Select(r => r.Path));
    }

    [Fact]
    public async Task A_file_changed_at_its_size_is_hashed_again_and_fetched_again()
    {
        // Same size, different bytes (a disk error, a tool rewriting it): the sizes alone would hand it to sherpa-onnx,
        // which ends the game on a model it cannot read.
        await Store().EnsureAsync(_model, null, CancellationToken.None);
        var tokens = Path.Combine(Final, "tokens.txt");
        var bytes = File.ReadAllBytes(tokens);
        bytes[0] ^= 1;
        File.WriteAllBytes(tokens, bytes);
        File.SetLastWriteTimeUtc(tokens, DateTime.UtcNow.AddMinutes(1)); // the stamp changes even on a coarse clock
        Assert.True(Store().IsReady(_model));
        _server.Requests.Clear();
        var reports = new ConcurrentQueue<ModelProgress>();
        await Store().EnsureAsync(_model, new SyncProgress(reports.Enqueue), CancellationToken.None);
        AssertComplete();
        Assert.Equal(["/org/repo/resolve/rev1/tokens.txt"], _server.Requests.Select(r => r.Path));
        Assert.Contains(reports, r => r.Stage == ModelStage.Verify);
    }

    [Fact]
    public async Task A_model_from_before_the_record_is_hashed_once_without_the_network()
    {
        await Store().EnsureAsync(_model, null, CancellationToken.None);
        var marker = Path.Combine(_root, "test-model.verified-copies.txt");
        Assert.Contains(Path.Combine(Final, "model.onnx"), File.ReadAllText(marker)); // a download is remembered
        File.Delete(marker); // as an older version left it
        _server.Requests.Clear();
        var reports = new ConcurrentQueue<ModelProgress>();
        await Store().EnsureAsync(_model, new SyncProgress(reports.Enqueue), CancellationToken.None);
        Assert.Empty(_server.Requests);
        Assert.Contains(reports, r => r.Stage == ModelStage.Verify); // hashed
        Assert.True(File.Exists(marker));

        reports.Clear();
        await Store().EnsureAsync(_model, new SyncProgress(reports.Enqueue), CancellationToken.None);
        Assert.Empty(reports); // remembered: not hashed again
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public void Default_root_honours_the_override()
    {
        var saved = Environment.GetEnvironmentVariable("SE2_VESPER_MODELS");
        try
        {
            Environment.SetEnvironmentVariable("SE2_VESPER_MODELS", @"D:\elsewhere");
            Assert.Equal(@"D:\elsewhere", ModelStore.DefaultRoot());
            Environment.SetEnvironmentVariable("SE2_VESPER_MODELS", null);
            Assert.EndsWith(Path.Combine("se2-vesper", "models"), ModelStore.DefaultRoot());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SE2_VESPER_MODELS", saved);
        }
    }

    [Fact]
    public void The_real_models_are_pinned()
    {
        foreach (var m in new[] { Models.SpeechToText, Models.Voice })
        {
            Assert.Matches("^[0-9a-f]{40}$", m.Revision);
            Assert.All(m.Files, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
        }
        Assert.InRange(Models.SpeechToText.TotalBytes + Models.Voice.TotalBytes, 700L << 20, 900L << 20);
    }

    /// <summary>Reports synchronously (Progress&lt;T&gt; would post to the thread pool, out of order).</summary>
    sealed class SyncProgress(Action<ModelProgress> report) : IProgress<ModelProgress>
    {
        public void Report(ModelProgress value) => report(value);
    }

    sealed class FakeServer : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new();

        public ConcurrentQueue<(string Path, long From)> Requests { get; } = new();

        public long CutAfter { get; set; } = -1;

        public bool IgnoreRange { get; set; }

        public bool Offline { get; set; }

        public bool DiskFull { get; set; }

        public int Corrupt { get; set; }

        public HttpStatusCode? Status { get; set; }

        public Action<long>? OnBytes { get; set; }

        readonly ConcurrentDictionary<string, int> _served = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var from = request.Headers.Range?.Ranges.First().From ?? 0;
            Requests.Enqueue((path, from));
            if (Offline)
                throw new HttpRequestException(HttpRequestError.ConnectionError, "No such host is known.",
                    new SocketException((int)SocketError.HostNotFound));
            if (Status is { } status)
                return Task.FromResult(new HttpResponseMessage(status));
            var bytes = Files[path];
            var n = _served.AddOrUpdate(path, 1, (_, v) => v + 1);
            if (n <= Corrupt)
                bytes = bytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
            var ranged = from > 0 && !IgnoreRange;
            var body = ranged ? bytes[(int)from..] : bytes;
            var cut = n == 1 && CutAfter >= 0 ? CutAfter - (ranged ? from : 0) : long.MaxValue;
            var response = new HttpResponseMessage(ranged ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StreamContent(new Body(body, cut, DiskFull, OnBytes == null ? null : s => OnBytes(from + s))),
            };
            return Task.FromResult(response);
        }
    }

    /// <summary>A response body that can die midway, like a dropped connection or a full disk while writing.</summary>
    sealed class Body(byte[] data, long cutAfter, bool diskFull, Action<long>? onBytes) : Stream
    {
        long _pos;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= cutAfter)
                throw new IOException("connection reset");
            if (diskFull && _pos > 0)
                throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            var n = (int)Math.Min(Math.Min(count, 16_384), Math.Min(data.Length - _pos, cutAfter - _pos));
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            onBytes?.Invoke(_pos);
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
