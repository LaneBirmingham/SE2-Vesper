using System.Collections.Concurrent;

namespace Vesper.Voice.Tests;

/// <summary>The speaker's queue, playback buffer, generation counter and state events, with a fake synthesizer and an
/// output nobody hears (the test pulls what the sound card would).</summary>
public class SpeakerTests
{
    static (Speaker Speaker, FakeSynth Synth, NullOutput Output, List<string> Log) Make(float volume = 1f,
        string rate = "+0%")
    {
        var synth = new FakeSynth();
        var output = new NullOutput();
        var log = new List<string>();
        var speaker = new Speaker("af_heart", synth, output, rate, volume, m => { lock (log) log.Add(m); },
            TimeSpan.FromMilliseconds(5));
        return (speaker, synth, output, log);
    }

    [Fact]
    public void Says_cleaned_text_in_order_and_skips_nothing_to_say()
    {
        var (sp, synth, _, _) = Make();
        using (sp)
        {
            sp.Say("**One** `two`");
            sp.Say("***");
            sp.Say("");
            sp.Say("Three.");
            Wait.For(() => synth.Calls.Count == 2, "two sentences");
            Assert.Equal(["One two", "Three."], synth.Calls.Select(c => c.Text));
            Assert.Equal("af_heart", sp.Voice);
        }
    }

    [Fact]
    public void Plays_at_the_volume_set_now_and_then_silence()
    {
        var (sp, synth, output, _) = Make(volume: 0.5f);
        using (sp)
        {
            synth.PieceLength = 100;
            sp.Say("Hello.");
            Wait.For(() => output.IsOpen && sp.Busy, "audio");
            Assert.Equal(24000, output.SampleRate);
            var first = output.Pull(60);
            Assert.All(first, x => Assert.Equal(0.25f, x));
            sp.Volume = 1.5f; // mid-sentence
            var rest = output.Pull(60);
            Assert.All(rest[..40], x => Assert.Equal(0.75f, x));
            Assert.All(rest[40..], x => Assert.Equal(0f, x));
            Wait.For(() => !sp.Busy, "idle");
        }
    }

    [Fact]
    public void Volume_is_kept_in_range_and_clips()
    {
        var (sp, synth, output, _) = Make();
        using (sp)
        {
            sp.Volume = 9f;
            Assert.Equal(1.5f, sp.Volume);
            sp.Volume = -1f;
            Assert.Equal(0f, sp.Volume);
            sp.Volume = 1.5f;
            synth.Value = 0.9f;
            sp.Say("Loud.");
            Wait.For(() => sp.Busy && output.IsOpen, "audio");
            Wait.For(() => !synth.Calls.IsEmpty && synth.FirstPiece.IsSet, "synth");
            Assert.All(output.Pull(100), x => Assert.Equal(1f, x));
        }
    }

    [Fact]
    public void Rate_applies_from_the_next_sentence()
    {
        var (sp, synth, _, _) = Make(rate: "+8%");
        using (sp)
        {
            sp.Say("One.");
            Wait.For(() => synth.Calls.Count == 1, "first");
            sp.SetRate("+50%");
            sp.Say("Two.");
            Wait.For(() => synth.Calls.Count == 2, "second");
            Assert.Equal([1.08f, 1.5f], synth.Calls.Select(c => c.Speed));
        }
    }

    [Fact]
    public void Stop_drops_what_is_buffered()
    {
        var (sp, synth, output, _) = Make();
        using (sp)
        {
            synth.PieceLength = 1000;
            sp.Say("Long.");
            Wait.For(() => output.IsOpen && sp.Busy && synth.FirstPiece.IsSet, "audio");
            output.Pull(10);
            sp.Stop();
            Assert.False(sp.Busy);
            Assert.All(output.Pull(100), x => Assert.Equal(0f, x));
        }
    }

    [Fact]
    public void Stop_refuses_audio_still_being_made_and_queued_sentences()
    {
        var (sp, synth, output, _) = Make();
        using (sp)
        {
            synth.Pieces = 3;
            synth.Gate = new ManualResetEventSlim(false);
            sp.Say("One.");
            sp.Say("Two.");
            sp.Say("Three.");
            synth.FirstPiece.Wait(TimeSpan.FromSeconds(5));
            sp.Stop(); // while "One." is half made, "Two." and "Three." are queued
            synth.Gate.Set();
            Wait.For(() => synth.Refused == 1, "the synthesizer to give up");
            Thread.Sleep(50);
            Assert.Equal(["One."], synth.Calls.Select(c => c.Text));
            Assert.All(output.Pull(500), x => Assert.Equal(0f, x));
            Wait.For(() => !sp.Busy, "idle");

            // and she speaks again afterwards
            synth.Pieces = 1;
            sp.Say("Four.");
            Wait.For(() => synth.Calls.Count == 2, "next sentence");
            Wait.For(() => sp.Busy, "buffered");
            Assert.Equal(0.5f, output.Pull(1)[0]);
        }
    }

    [Fact]
    public void Reports_speaking_on_and_off()
    {
        var (sp, synth, output, _) = Make();
        var events = new ConcurrentQueue<bool>();
        sp.SpeakingChanged += events.Enqueue;
        using (sp)
        {
            synth.PieceLength = 200;
            sp.Say("Hi.");
            Wait.For(() => events.Contains(true), "speaking");
            output.Pull(200);
            Wait.For(() => events.Count == 2, "quiet");
            Assert.Equal([true, false], events);
        }
    }

    [Fact]
    public void Opens_the_output_on_warm_and_reopens_a_lost_one()
    {
        var (sp, _, output, _) = Make();
        using (sp)
        {
            sp.Warm();
            Assert.Equal(1, output.Opened);
            output.Lose();
            sp.Say("Back.");
            Wait.For(() => output.Opened == 2, "reopen");
        }
    }

    [Fact]
    public void Without_a_device_she_logs_and_drops_the_audio()
    {
        var (sp, synth, output, log) = Make();
        using (sp)
        {
            output.Fail = true;
            sp.Say("Nobody hears this.");
            Wait.For(() => { lock (log) return log.Count > 0; }, "a log line");
            Wait.For(() => !sp.Busy, "dropped");
            Assert.Contains("no output device", log[0]);
            output.Fail = false;
            sp.Say("Now.");
            Wait.For(() => output.IsOpen, "opened");
        }
    }

    [Fact]
    public void A_failing_synthesizer_is_logged_and_she_carries_on()
    {
        var synth = new ThrowingSynth();
        var log = new List<string>();
        using var sp = new Speaker("af_heart", synth, new NullOutput(), log: m => { lock (log) log.Add(m); });
        sp.Say("Boom.");
        Wait.For(() => { lock (log) return log.Count == 1; }, "log");
        Assert.Contains("boom", log[0]);
        Wait.For(() => !sp.Busy, "idle");
    }

    [Fact]
    public void Dispose_releases_everything_and_later_calls_do_nothing()
    {
        var (sp, synth, output, _) = Make();
        sp.Warm();
        sp.Dispose();
        Assert.True(synth.Disposed);
        Assert.False(output.IsOpen);
        sp.Say("Too late.");
        sp.Stop();
        Assert.False(sp.Busy);
        sp.Dispose();
    }

    [Fact]
    public void Dispose_does_not_wait_out_a_stuck_sentence_and_its_thread_disposes_the_synth_after()
    {
        var synth = new BlockingSynth();
        var output = new NullOutput();
        var sp = new Speaker("af_heart", synth, output, log: _ => { }) { JoinTimeout = TimeSpan.FromMilliseconds(50) };
        sp.Say("Stuck.");
        Assert.True(synth.Entered.Wait(TimeSpan.FromSeconds(5)));
        var t = System.Diagnostics.Stopwatch.StartNew();
        sp.Dispose();
        Assert.True(t.Elapsed < TimeSpan.FromSeconds(3));
        Assert.False(synth.Disposed); // still making a sentence with it
        Assert.False(sp.SynthReleased);
        sp.Warm(); // nothing reopens the output after Dispose
        synth.Gate.Set(); // the sentence ends; its audio is refused, no device is opened for it
        Wait.For(() => synth.Disposed, "the synth thread to dispose the synthesizer");
        Assert.True(sp.SynthReleased);
        Assert.Equal(0, output.Opened);
        Assert.False(output.IsOpen);
    }

    /// <summary>Makes one sentence that waits on <see cref="Gate"/> before emitting anything.</summary>
    sealed class BlockingSynth : ISynth
    {
        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Gate { get; } = new();

        public volatile bool Disposed;

        public int SampleRate => 24000;

        public void Synth(string text, float speed, Func<float[], bool> emit)
        {
            Entered.Set();
            Gate.Wait(TimeSpan.FromSeconds(30));
            emit(new float[100]);
        }

        public void Dispose() => Disposed = true;
    }

    sealed class ThrowingSynth : ISynth
    {
        public int SampleRate => 24000;

        public void Synth(string text, float speed, Func<float[], bool> emit) => throw new InvalidOperationException("boom");

        public void Dispose()
        {
        }
    }
}
