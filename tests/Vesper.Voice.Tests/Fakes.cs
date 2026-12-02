using System.Collections.Concurrent;

namespace Vesper.Voice.Tests;

/// <summary>A microphone stream the test feeds by hand.</summary>
sealed class FakeCapture : ICaptureSource
{
    public string Name => "Fake Mic";

    public bool Started { get; private set; }

    public bool Disposed { get; private set; }

    public event CaptureHandler? Samples;

    public void Start() => Started = true;

    public void Push(float[] block) => Samples?.Invoke(block);

    public void Dispose() => Disposed = true;
}

/// <summary>A synthesizer that emits <see cref="Pieces"/> pieces of <see cref="PieceLength"/> samples per sentence
/// (sample value <see cref="Value"/>), optionally waiting on <see cref="Gate"/> before each piece after the first.</summary>
sealed class FakeSynth : ISynth
{
    public int SampleRate => 24000;

    public int Pieces { get; set; } = 1;

    public int PieceLength { get; set; } = 100;

    public float Value { get; set; } = 0.5f;

    public ManualResetEventSlim? Gate { get; set; }

    /// <summary>Set when the first piece of a sentence has been emitted.</summary>
    public ManualResetEventSlim FirstPiece { get; } = new();

    public ConcurrentQueue<(string Text, float Speed)> Calls { get; } = new();

    public int Refused;

    public bool Disposed { get; private set; }

    public void Synth(string text, float speed, Func<float[], bool> emit)
    {
        Calls.Enqueue((text, speed));
        for (var i = 0; i < Pieces; i++)
        {
            if (i > 0)
                Gate?.Wait(TimeSpan.FromSeconds(10));
            var ok = emit(Enumerable.Repeat(Value, PieceLength).ToArray());
            if (i == 0)
                FirstPiece.Set();
            if (!ok)
            {
                Interlocked.Increment(ref Refused);
                return;
            }
        }
    }

    public void Dispose() => Disposed = true;
}

static class Wait
{
    /// <summary>Polls until <paramref name="condition"/> holds (threads are involved), failing after 5 s.</summary>
    public static void For(Func<bool> condition, string what)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > end)
                Assert.Fail("timed out waiting for " + what);
            Thread.Sleep(5);
        }
    }
}
