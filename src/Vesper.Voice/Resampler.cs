using NAudio.Dsp;

namespace Vesper.Voice;

/// <summary>
/// Streaming mono sample-rate conversion (WDL's windowed sinc, from NAudio): blocks in at one rate as they arrive,
/// blocks out at another. Used for the microphone (device rate to 16 kHz) and to feed Kokoro's 24 kHz to the
/// transcriber in tests.
/// </summary>
internal sealed class Resampler
{
    readonly WdlResampler _wdl = new();
    readonly double _ratio;
    float[] _out = new float[4096];

    public Resampler(int from, int to)
    {
        From = from;
        To = to;
        _ratio = (double)to / from;
        _wdl.SetMode(interp: true, filtercnt: 0, sinc: true, sinc_size: 64, sinc_interpsize: 32);
        _wdl.SetFeedMode(wantInputDriven: true);
        _wdl.SetRates(from, to);
    }

    public int From { get; }

    public int To { get; }

    /// <summary>Converts the next block; the result is only valid until the next call.</summary>
    public ReadOnlySpan<float> Process(ReadOnlySpan<float> input)
    {
        if (From == To)
            return input;
        if (input.Length == 0)
            return [];
        var n = _wdl.ResamplePrepare(input.Length, 1, out var inbuf);
        input[..Math.Min(n, input.Length)].CopyTo(inbuf);
        var max = (int)(input.Length * _ratio) + 64;
        if (_out.Length < max)
            _out = new float[max * 2];
        var got = _wdl.ResampleOut(_out, Math.Min(n, input.Length), max, 1);
        return _out.AsSpan(0, got);
    }

    /// <summary>A whole recording at once (the filter's delay flushed with silence, the length kept exact).</summary>
    public static float[] Convert(ReadOnlySpan<float> input, int from, int to)
    {
        if (from == to)
            return input.ToArray();
        var r = new Resampler(from, to);
        var want = (int)Math.Round(input.Length * (double)to / from);
        var result = new List<float>(want + 128);
        const int Block = 4096;
        for (var i = 0; i < input.Length; i += Block)
            result.AddRange(r.Process(input.Slice(i, Math.Min(Block, input.Length - i))));
        var pad = new float[Block];
        for (var k = 0; k < 4 && result.Count < want; k++)
            result.AddRange(r.Process(pad));
        if (result.Count > want)
            result.RemoveRange(want, result.Count - want);
        while (result.Count < want)
            result.Add(0f);
        return [.. result];
    }
}
