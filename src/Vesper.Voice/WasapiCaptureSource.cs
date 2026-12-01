using System.Buffers.Binary;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Vesper.Companion.Speech;

namespace Vesper.Voice;

/// <summary>
/// A WASAPI shared-mode microphone stream (NAudio's WasapiRecorder) in the device's own format (always accepted), mixed to mono and resampled
/// to 16 kHz here. If the device goes away (unplugged, disabled), it tries again every two seconds: the same device,
/// or for the Windows default whatever is the default now.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WasapiCaptureSource : ICaptureSource
{
    const int BufferMs = 40;

    readonly string? _deviceId; // null: the Windows default
    readonly Action<string> _log;
    readonly Lock _lock = new();
    WasapiRecorder? _capture;
    Resampler? _resampler;
    WaveFormat? _format;
    float[] _mono = new float[4096];
    Timer? _retry;
    bool _started;
    bool _disposed;

    public WasapiCaptureSource(MMDevice? device, Action<string>? log = null)
    {
        _deviceId = device?.ID;
        Name = device?.FriendlyName ?? DefaultName() ?? "default microphone";
        _log = log ?? (_ => { });
    }

    public string Name { get; private set; }

    public event CaptureHandler? Samples;

    public void Start()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
                return;
            Open();
            _started = true;
        }
    }

    /// <summary>Finds the device and starts capturing (under the lock). Throws when it is gone.</summary>
    void Open()
    {
        var capture = Audio.WithoutSyncContext(() =>
        {
            using var devices = new MMDeviceEnumerator();
            var device = _deviceId == null
                ? devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
                : devices.GetDevice(_deviceId);
            if (device.State != DeviceState.Active)
                throw new InvalidOperationException($"the microphone {device.FriendlyName} is {device.State}");
            Name = device.FriendlyName;
            return new WasapiRecorderBuilder().WithDevice(device).WithSharedMode().WithEventSync()
                .WithBufferLength(BufferMs).Build();
        });
        try
        {
            _format = capture.WaveFormat.AsStandardWaveFormat(); // the mix format is WAVE_FORMAT_EXTENSIBLE
            _resampler = new Resampler(_format.SampleRate, IMicrophone.SampleRate);
            capture.DataAvailable += OnData;
            capture.RecordingStopped += OnStopped;
            capture.StartRecording();
        }
        catch
        {
            capture.Dispose();
            throw;
        }
        _capture = capture;
    }

    void OnData(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        var format = _format;
        var resampler = _resampler;
        if (format == null || resampler == null)
            return;
        var frames = ToMono(data, format, ref _mono);
        var block = resampler.Process(_mono.AsSpan(0, frames));
        if (block.Length > 0)
            Samples?.Invoke(block);
    }

    /// <summary>Device bytes (float or 16/24/32-bit PCM, any channel count) to mono floats in <paramref name="mono"/>;
    /// returns the frame count.</summary>
    internal static int ToMono(ReadOnlySpan<byte> data, WaveFormat format, ref float[] mono)
    {
        var channels = Math.Max(1, format.Channels);
        var bytes = format.BitsPerSample / 8;
        var frame = bytes * channels;
        var frames = data.Length / frame;
        if (mono.Length < frames)
            mono = new float[frames * 2];
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
        for (var f = 0; f < frames; f++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var s = data.Slice(f * frame + c * bytes, bytes);
                sum += (bytes, isFloat) switch
                {
                    (4, true) => BinaryPrimitives.ReadSingleLittleEndian(s),
                    (8, true) => (float)BinaryPrimitives.ReadDoubleLittleEndian(s),
                    (2, _) => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
                    (3, _) => ((s[0] << 8) | (s[1] << 16) | (s[2] << 24)) / 2147483648f,
                    (4, _) => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
                    _ => 0f,
                };
            }
            mono[f] = sum / channels;
        }
        return frames;
    }

    void OnStopped(object? sender, StoppedEventArgs e)
    {
        lock (_lock)
        {
            if (_disposed || !ReferenceEquals(sender, _capture))
                return;
            _log($"microphone stopped: {e.Exception?.Message ?? "the device went away"}; trying again every 2 s");
            Drop();
            _retry ??= new Timer(_ => Retry(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
    }

    void Retry()
    {
        lock (_lock)
        {
            if (_disposed || _capture != null)
                return;
            try
            {
                Open();
                _retry?.Dispose();
                _retry = null;
                _log($"microphone back: {Name}");
            }
            catch (Exception)
            {
                Drop();
            }
        }
    }

    void Drop()
    {
        var c = _capture;
        _capture = null;
        if (c == null)
            return;
        c.DataAvailable -= OnData;
        c.RecordingStopped -= OnStopped;
        // Disposing joins the capture thread; never from that thread itself (RecordingStopped runs on it).
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                c.Dispose();
            }
            catch (Exception)
            {
            }
        });
    }

    static string? DefaultName()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            return devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console).FriendlyName;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        WasapiRecorder? c;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _retry?.Dispose();
            _retry = null;
            c = _capture;
            _capture = null;
        }
        if (c == null)
            return;
        c.DataAvailable -= OnData;
        c.RecordingStopped -= OnStopped;
        try
        {
            c.Dispose();
        }
        catch (Exception)
        {
        }
    }
}
