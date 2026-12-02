using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Vesper.Voice;

/// <summary>WASAPI shared-mode playback, kept open (playing silence) between replies. It follows the Windows default
/// output (stream routing: switching to a headset mid-game moves her voice along), and Windows converts her 24 kHz
/// mono to the device's format.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WasapiOutput(Action<string>? log = null) : IAudioOutput
{
    const int LatencyMs = 80; // the game keeps the CPU busy: a short buffer would crackle

    WasapiPlayer? _player;
    volatile bool _open;

    public bool IsOpen => _open;

    public void Open(int sampleRate, AudioFill fill)
    {
        Close();
        var player = Audio.WithoutSyncContext(Create);
        try
        {
            player.Init(new Pull(WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1), fill));
            player.PlaybackStopped += (_, e) =>
            {
                _open = false; // the device went away: the next sentence reopens
                if (e.Exception != null)
                    log?.Invoke($"voice output stopped: {e.Exception.Message}");
            };
            player.Play();
        }
        catch
        {
            player.Dispose();
            throw;
        }
        _player = player;
        _open = true;
    }

    static WasapiPlayer Create()
    {
        WasapiPlayerBuilder Builder() => new WasapiPlayerBuilder().WithSharedMode().WithEventSync()
            .WithLatency(LatencyMs).WithMmcssThreadPriority("Audio");
        try
        {
            // Activation completes on a COM worker thread: wait for it off the caller's thread.
            return Task.Run(() => Builder().WithDefaultDeviceStreamRouting().BuildAsync()).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return Builder().Build(); // the default device as it is now
        }
    }

    void Close()
    {
        _open = false;
        var p = Interlocked.Exchange(ref _player, null);
        try
        {
            p?.Dispose();
        }
        catch (Exception)
        {
        }
    }

    public void Dispose() => Close();

    /// <summary>The endless provider: always a full buffer (the player stops at an empty read).</summary>
    sealed class Pull(WaveFormat format, AudioFill fill) : IWaveProvider
    {
        public WaveFormat WaveFormat => format;

        public int Read(Span<byte> buffer)
        {
            var n = buffer.Length & ~3;
            var samples = MemoryMarshal.Cast<byte, float>(buffer[..n]);
            try
            {
                fill(samples);
            }
            catch (Exception)
            {
                samples.Clear();
            }
            return n;
        }
    }
}

/// <summary>An output that plays nowhere: <see cref="Pull"/> stands in for the sound card (tests, and the smoke
/// tool, which must not make a sound while the user may be in game).</summary>
internal sealed class NullOutput : IAudioOutput
{
    AudioFill? _fill;

    public bool IsOpen { get; private set; }

    public int SampleRate { get; private set; }

    public int Opened { get; private set; }

    /// <summary>When set, Open throws (no device).</summary>
    public bool Fail { get; set; }

    public void Open(int sampleRate, AudioFill fill)
    {
        if (Fail)
            throw new InvalidOperationException("no output device");
        _fill = fill;
        SampleRate = sampleRate;
        IsOpen = true;
        Opened++;
    }

    /// <summary>What the sound card would get next.</summary>
    public float[] Pull(int n)
    {
        var a = new float[n];
        _fill?.Invoke(a);
        return a;
    }

    /// <summary>The device went away.</summary>
    public void Lose() => IsOpen = false;

    public void Dispose() => IsOpen = false;
}

internal static class Audio
{
    /// <summary>NAudio's WASAPI classes capture SynchronizationContext.Current and raise their stopped events through
    /// it; inside the game that could be a UI thread. Created here, they raise them on their own thread.</summary>
    internal static T WithoutSyncContext<T>(Func<T> make)
    {
        var saved = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return make();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(saved);
        }
    }

    /// <summary>Root mean square of a block (0..1), the HUD's level meter.</summary>
    internal static float Rms(ReadOnlySpan<float> block)
    {
        if (block.Length == 0)
            return 0f;
        double sum = 0;
        foreach (var x in block)
            sum += x * x;
        return (float)Math.Sqrt(sum / block.Length);
    }
}
