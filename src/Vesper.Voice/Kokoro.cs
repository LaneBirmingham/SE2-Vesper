using System.Runtime.InteropServices;
using System.Text;
using SherpaOnnx;

namespace Vesper.Voice;

/// <summary>A speech synthesizer as the speaker uses it (Kokoro here, a fake in tests).</summary>
internal interface ISynth : IDisposable
{
    int SampleRate { get; }

    /// <summary>Speaks <paramref name="text"/> at <paramref name="speed"/>, handing over the audio in pieces (one per
    /// sentence) as it is made; stops early once <paramref name="emit"/> returns false.</summary>
    void Synth(string text, float speed, Func<float[], bool> emit);
}

/// <summary>
/// Kokoro 82M (int8) through sherpa-onnx on a few CPU threads, phonemes from <see cref="Phonemizer"/>. About 0.3 s
/// for a short sentence. Not thread-safe: the speaker calls it from its one synthesis thread.
/// </summary>
internal sealed class KokoroSynth : ISynth
{
    readonly Phonemizer _phonemizer;
    readonly int _speaker;
    nint _tts;

    /// <param name="dir">The kokoro-int8-multi-lang-v1_0 folder.</param>
    /// <param name="voice">A voice id from <see cref="KokoroVoices"/>.</param>
    public KokoroSynth(string dir, string voice, int threads = 4)
    {
        _speaker = KokoroVoices.SpeakerId(voice);
        if (_speaker < 0)
            throw new ArgumentException($"unknown voice {voice}", nameof(voice));
        var model = Path.Combine(dir, "model.int8.onnx");
        var voices = Path.Combine(dir, "voices.bin");
        var tokens = Path.Combine(dir, "tokens.txt");
        var british = KokoroVoices.IsBritish(voice);
        var lexicon = Path.Combine(dir, british ? "lexicon-gb-en.txt" : "lexicon-us-en.txt");
        foreach (var f in new[] { model, voices, tokens, lexicon })
            if (!File.Exists(f))
                throw new FileNotFoundException($"voice model file missing: {f}", f);

        _phonemizer = Phonemizer.Load(lexicon, british, tokens);

        Native.Ensure();
        var config = new OfflineTtsConfig();
        config.Model.Kokoro.Model = model;
        config.Model.Kokoro.Voices = voices;
        config.Model.Kokoro.Tokens = tokens;
        config.Model.NumThreads = threads; // leave the game its cores
        config.Model.Provider = "cpu";
        config.MaxNumSentences = 1;
        _tts = SherpaApi.SherpaOnnxCreateOfflineTts(ref config);
        if (_tts == 0)
            throw new InvalidOperationException($"sherpa-onnx could not load the Kokoro model in {dir}");
        SampleRate = SherpaApi.SherpaOnnxOfflineTtsSampleRate(_tts);
        var speakers = SherpaApi.SherpaOnnxOfflineTtsNumSpeakers(_tts);
        if (_speaker >= speakers)
        {
            Dispose();
            throw new ArgumentException($"voice {voice} is speaker {_speaker}, the model has {speakers}", nameof(voice));
        }
    }

    public int SampleRate { get; }

    public string Voice => KokoroVoices.All[_speaker].Id;

    /// <summary>The phonemes she would say (the smoke tool's "phonemes" command).</summary>
    internal List<string> Phonemes(string text) => _phonemizer.Phonemize(text);

    public void Synth(string text, float speed, Func<float[], bool> emit)
    {
        var tts = _tts;
        ObjectDisposedException.ThrowIf(tts == 0, this);
        var sentences = _phonemizer.Phonemize(text);
        if (sentences.Count == 0)
            return;

        // Codepoints per sentence, flattened, with their lengths: sherpa turns each into one model run and calls back
        // with its audio, so the first sentence plays while the next is made.
        var lens = new int[sentences.Count];
        var all = new List<int>();
        for (var k = 0; k < sentences.Count; k++)
        {
            var start = all.Count;
            foreach (var rune in sentences[k].EnumerateRunes())
                all.Add(rune.Value);
            lens[k] = all.Count - start;
        }
        var points = all.ToArray();
        var pin1 = GCHandle.Alloc(points, GCHandleType.Pinned);
        var pin2 = GCHandle.Alloc(lens, GCHandleType.Pinned);
        Exception? failure = null;
        SherpaApi.ProgressCallback callback = (samples, n, _, _) =>
        {
            try
            {
                if (n <= 0)
                    return 1;
                var pcm = new float[n];
                Marshal.Copy(samples, pcm, 0, n);
                return emit(pcm) ? 1 : 0;
            }
            catch (Exception e)
            {
                failure = e; // never let an exception cross the native frames
                return 0;
            }
        };
        try
        {
            var config = new SherpaApi.GenerationConfig
            {
                SilenceScale = 0.2f,
                Speed = speed,
                Sid = _speaker,
                ReferenceText = "",
                NumSteps = 5,
                Extra = "{}",
                PhonemeCodepoints = pin1.AddrOfPinnedObject(),
                PhonemeCodepointsLens = pin2.AddrOfPinnedObject(),
                PhonemeCodepointsNumSentences = sentences.Count,
            };
            var utf8 = Encoding.UTF8.GetBytes(text + "\0");
            var audio = SherpaApi.SherpaOnnxOfflineTtsGenerateWithConfig(tts, utf8, ref config, callback, 0);
            if (audio != 0)
                SherpaApi.SherpaOnnxDestroyOfflineTtsGeneratedAudio(audio);
        }
        finally
        {
            GC.KeepAlive(callback);
            pin1.Free();
            pin2.Free();
        }
        if (failure != null)
            throw new InvalidOperationException("voice output failed", failure);
    }

    public void Dispose()
    {
        var tts = Interlocked.Exchange(ref _tts, 0);
        if (tts != 0)
            SherpaApi.SherpaOnnxDestroyOfflineTts(tts);
    }
}
