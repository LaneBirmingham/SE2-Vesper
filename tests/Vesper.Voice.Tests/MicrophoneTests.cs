using NAudio.Wave;
using Vesper.Companion.Speech;

namespace Vesper.Voice.Tests;

public class MicrophoneTests
{
    const int Rate = IMicrophone.SampleRate;

    static float[] Ramp(int from, int count) => Enumerable.Range(from, count).Select(i => (float)i).ToArray();

    static (Microphone Mic, FakeCapture Source) Make(double endDelay = 0)
    {
        var source = new FakeCapture();
        return (new Microphone(source, TimeSpan.FromSeconds(endDelay)), source);
    }

    [Fact]
    public void Keeps_only_the_last_preroll_before_the_press()
    {
        var (mic, src) = Make();
        for (var t = 0; t < Rate; t += 800) // 1 s in 50 ms blocks
            src.Push(Ramp(t, 800));
        mic.Begin();
        var audio = mic.End();
        var preroll = (int)(IMicrophone.PrerollSeconds * Rate);
        Assert.Equal(Ramp(Rate - preroll, preroll), audio);
    }

    [Fact]
    public void Keeps_what_is_said_while_held_after_the_preroll()
    {
        var (mic, src) = Make();
        src.Push(Ramp(0, 100)); // less than the pre-roll
        Assert.False(mic.Recording);
        mic.Begin();
        Assert.True(mic.Recording);
        src.Push(Ramp(100, 7000)); // one block longer than the ring
        src.Push(Ramp(7100, 50));
        var audio = mic.End();
        Assert.False(mic.Recording);
        Assert.Equal(Ramp(0, 7150), audio);
    }

    [Fact]
    public void Stops_keeping_at_the_maximum_length()
    {
        var (mic, src) = Make();
        mic.Begin();
        var block = new float[Rate];
        for (var s = 0; s < IMicrophone.MaxTalkSeconds + 3; s++)
            src.Push(block);
        Assert.Equal(IMicrophone.MaxTalkSeconds * Rate, mic.End().Length);
    }

    [Fact]
    public void After_end_the_old_preroll_is_gone_and_nothing_is_kept()
    {
        var (mic, src) = Make();
        src.Push(Ramp(0, 1000));
        Assert.Empty(mic.End()); // not recording: nothing
        src.Push(Ramp(5000, 10));
        mic.Begin();
        Assert.Equal(Ramp(5000, 10), mic.End()); // the ring was cleared by End
    }

    [Fact]
    public void Level_is_the_rms_of_the_latest_block_recording_or_not()
    {
        var (mic, src) = Make();
        src.Push(Enumerable.Repeat(0.5f, 800).ToArray());
        Assert.Equal(0.5f, mic.Level, 4);
        mic.Begin();
        src.Push(Enumerable.Range(0, 800).Select(i => i % 2 == 0 ? 0.3f : -0.3f).ToArray());
        Assert.Equal(0.3f, mic.Level, 4);
    }

    [Fact]
    public async Task End_waits_for_the_last_syllable()
    {
        var (mic, src) = Make(endDelay: 0.12);
        mic.Begin();
        src.Push(Ramp(0, 10));
        var late = Task.Run(() =>
        {
            Thread.Sleep(30);
            src.Push(Ramp(10, 10)); // arrives after the key was released
        });
        var t = System.Diagnostics.Stopwatch.StartNew();
        var audio = mic.End();
        await late;
        Assert.True(t.ElapsedMilliseconds >= 100);
        Assert.Equal(Ramp(0, 20), audio);
    }

    [Fact]
    public void Start_and_dispose_reach_the_device()
    {
        var (mic, src) = Make();
        Assert.Equal("Fake Mic", mic.Name);
        mic.Start();
        Assert.True(src.Started);
        mic.Dispose();
        Assert.True(src.Disposed);
    }

    [Fact]
    public void A_wav_file_can_stand_in_for_the_microphone()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vesper-mic-{Guid.NewGuid():N}.wav");
        try
        {
            using (var w = new WaveFileWriter(path, new WaveFormat(Rate, 16, 1)))
                w.WriteSamples(Enumerable.Repeat(0.25f, 1600).ToArray(), 0, 1600);
            Environment.SetEnvironmentVariable("SE2_VESPER_MIC_FILE", path);
            var (mic, _) = Make();
            mic.Begin();
            var audio = mic.End();
            Assert.Equal(1600, audio.Length);
            Assert.All(audio, x => Assert.Equal(0.25f, x, 3));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SE2_VESPER_MIC_FILE", null);
            File.Delete(path);
        }
    }
}

public class CaptureFormatTests
{
    [Fact]
    public void Float_stereo_is_averaged()
    {
        var bytes = new byte[4 * 4];
        BitConverter.TryWriteBytes(bytes.AsSpan(0), 0.5f);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), -0.25f);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), 1f);
        BitConverter.TryWriteBytes(bytes.AsSpan(12), 1f);
        var mono = new float[1];
        var n = WasapiCaptureSource.ToMono(bytes, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), ref mono);
        Assert.Equal(2, n);
        Assert.Equal([0.125f, 1f], mono[..2]);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void Pcm_is_scaled_to_one(int bits)
    {
        var bytes = bits / 8;
        var data = new byte[bytes * 2];
        // half scale, then minus full scale
        var half = 1L << (bits - 2);
        var min = -(1L << (bits - 1));
        for (var b = 0; b < bytes; b++)
        {
            data[b] = (byte)(half >> (8 * b));
            data[bytes + b] = (byte)(min >> (8 * b));
        }
        var mono = new float[2];
        var n = WasapiCaptureSource.ToMono(data, new WaveFormat(48000, bits, 1), ref mono);
        Assert.Equal(2, n);
        Assert.Equal(0.5f, mono[0], 4);
        Assert.Equal(-1f, mono[1], 4);
    }
}

public class ResamplerTests
{
    static float[] Sine(double freq, int rate, double seconds, float amp = 0.9f) =>
        Enumerable.Range(0, (int)(rate * seconds)).Select(i => (float)(amp * Math.Sin(2 * Math.PI * freq * i / rate))).ToArray();

    static double Rms(ReadOnlySpan<float> a) => Audio.Rms(a);

    static double Frequency(float[] a, int rate)
    {
        var crossings = 0;
        for (var i = 1; i < a.Length; i++)
            if (a[i - 1] < 0 && a[i] >= 0)
                crossings++;
        return crossings * (double)rate / a.Length;
    }

    [Theory]
    [InlineData(48000)]
    [InlineData(44100)]
    [InlineData(24000)]
    public void Keeps_speech_band_tones(int from)
    {
        var output = Resampler.Convert(Sine(1000, from, 1), from, 16000);
        Assert.Equal(16000, output.Length);
        var middle = output.AsSpan(1000, 14000).ToArray();
        Assert.InRange(Frequency(middle, 16000), 990, 1010);
        Assert.InRange(Rms(middle), 0.9 / Math.Sqrt(2) * 0.95, 0.9 / Math.Sqrt(2) * 1.05);
    }

    [Fact]
    public void Removes_what_16_kHz_cannot_hold_instead_of_aliasing_it()
    {
        var output = Resampler.Convert(Sine(12000, 48000, 1), 48000, 16000);
        Assert.True(Rms(output.AsSpan(1000, 14000)) < 0.05);
    }

    [Fact]
    public void Streams_in_uneven_blocks()
    {
        var input = Sine(440, 48000, 2);
        var r = new Resampler(48000, 16000);
        var total = 0;
        var rnd = new Random(1);
        for (var i = 0; i < input.Length;)
        {
            var n = Math.Min(rnd.Next(1, 2000), input.Length - i);
            total += r.Process(input.AsSpan(i, n)).Length;
            i += n;
        }
        Assert.InRange(total, 32000 - 100, 32000);
    }
}
