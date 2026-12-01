using NAudio.Wave;
using Vesper.Companion.Speech;

namespace Vesper.Voice;

/// <summary>Where the microphone's audio comes from: 16 kHz mono blocks as they arrive (WASAPI, or a fake).</summary>
internal interface ICaptureSource : IDisposable
{
    string Name { get; }

    /// <summary>Raised on the capture thread for every block (16 kHz mono, -1..1).</summary>
    event CaptureHandler? Samples;

    /// <summary>Opens the device stream. Throws when the device is gone.</summary>
    void Start();
}

internal delegate void CaptureHandler(ReadOnlySpan<float> block);

/// <summary>
/// The microphone (voice.py Microphone). The stream stays open while she runs, so the first word is never clipped,
/// but audio is only kept while push-to-talk is held, plus the 0.3 s before the press; everything else is dropped as
/// it arrives.
/// </summary>
internal sealed class Microphone : IMicrophone
{
    const int Rate = IMicrophone.SampleRate;
    static readonly int Preroll = (int)(IMicrophone.PrerollSeconds * Rate);
    const int MaxSamples = IMicrophone.MaxTalkSeconds * Rate;

    readonly ICaptureSource _source;
    readonly TimeSpan _endDelay;
    readonly Lock _lock = new();
    readonly float[] _ring = new float[Preroll]; // the last 0.3 s while not recording
    int _ringAt; // next write position
    int _ringFill; // valid samples in the ring
    float[]? _talk; // kept audio while recording
    int _talkLength;
    volatile float _level;

    public Microphone(ICaptureSource source, TimeSpan? endDelay = null)
    {
        _source = source;
        _endDelay = endDelay ?? TimeSpan.FromSeconds(0.12);
        _source.Samples += OnSamples;
    }

    public string Name => _source.Name;

    public float Level => _level;

    public bool Recording
    {
        get
        {
            lock (_lock)
                return _talk != null;
        }
    }

    public void Start() => _source.Start();

    public void Begin()
    {
        lock (_lock)
        {
            if (_talk != null)
                return; // already held
            _talk = new float[Math.Max(Rate * 4, _ringFill)];
            _talkLength = 0;
            // the pre-roll, oldest first
            var start = (_ringAt - _ringFill + Preroll) % Preroll;
            for (var k = 0; k < _ringFill; k++)
                _talk[_talkLength++] = _ring[(start + k) % Preroll];
            _ringFill = 0;
        }
    }

    public float[] End()
    {
        if (_endDelay > TimeSpan.Zero)
            Thread.Sleep(_endDelay); // the last syllable is still in the device buffer
        float[] audio;
        lock (_lock)
        {
            audio = _talk == null ? [] : _talk.AsSpan(0, _talkLength).ToArray();
            _talk = null;
            _talkLength = 0;
            _ringFill = 0;
        }
        // Tests: a 16 kHz mono wav stands in for what was said while the key was held (voice.py, same variable).
        if (Environment.GetEnvironmentVariable("SE2_VESPER_MIC_FILE") is { Length: > 0 } fake)
            return ReadWav(fake);
        return audio;
    }

    void OnSamples(ReadOnlySpan<float> block)
    {
        _level = Audio.Rms(block);
        lock (_lock)
        {
            if (_talk != null)
            {
                var n = Math.Min(block.Length, MaxSamples - _talkLength);
                if (n <= 0)
                    return;
                if (_talkLength + n > _talk.Length)
                    Array.Resize(ref _talk, Math.Min(MaxSamples, Math.Max(_talk.Length * 2, _talkLength + n)));
                block[..n].CopyTo(_talk.AsSpan(_talkLength));
                _talkLength += n;
                return;
            }
            // only the newest 0.3 s matter
            var src = block.Length > Preroll ? block[^Preroll..] : block;
            foreach (var x in src)
            {
                _ring[_ringAt] = x;
                _ringAt = (_ringAt + 1) % Preroll;
            }
            _ringFill = Math.Min(Preroll, _ringFill + src.Length);
        }
    }

    /// <summary>A wav file as 16 kHz mono floats (any rate, channels or sample format).</summary>
    internal static float[] ReadWav(string path)
    {
        using var reader = new WaveFileReader(path);
        var provider = reader.ToSampleProvider();
        var channels = provider.WaveFormat.Channels;
        var all = new List<float>();
        var buf = new float[4096 * channels];
        int n;
        while ((n = provider.Read(buf)) > 0)
            for (var k = 0; k + channels <= n; k += channels)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++)
                    sum += buf[k + c];
                all.Add(sum / channels);
            }
        return Resampler.Convert(all.ToArray(), provider.WaveFormat.SampleRate, Rate);
    }

    public void Dispose()
    {
        _source.Samples -= OnSamples;
        _source.Dispose();
    }
}
