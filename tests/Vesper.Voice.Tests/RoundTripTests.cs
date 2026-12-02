using System.Text.RegularExpressions;
using Vesper.Companion.Speech;

namespace Vesper.Voice.Tests;

/// <summary>
/// The real models (skipped until they are in the models folder): Kokoro speaks, the audio goes to 16 kHz as the
/// microphone's would, Parakeet writes it down, and the words must come back. Nothing is played or recorded.
/// </summary>
[Collection("models")]
public class RoundTripTests
{
    static readonly ModelStore Store = new();

    static string Stt => Models.SpeechToText.PathOf(Store.Root);

    static string Tts => Models.Voice.PathOf(Store.Root);

    static void NeedModels() =>
        Skip.IfNot(Store.IsReady(Models.SpeechToText) && Store.IsReady(Models.Voice),
            $"models not downloaded to {Store.Root} (Vesper.Voice.Smoke download)");

    static readonly Lazy<ParakeetTranscriber> Ears = new(() => new ParakeetTranscriber(Stt));

    static float[] Speak(string voice, string text, float speed = 1f)
    {
        using var k = new KokoroSynth(Tts, voice);
        var audio = new List<float>();
        k.Synth(text, speed, pcm =>
        {
            audio.AddRange(pcm);
            return true;
        });
        return Resampler.Convert(audio.ToArray(), k.SampleRate, IMicrophone.SampleRate);
    }

    static string[] Words(string s) =>
        Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9.\s]", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.TrimEnd('.')).Where(w => w.Length > 0).ToArray();

    /// <summary>Word edit distance over the expected length.</summary>
    static double ErrorRate(string expected, string actual)
    {
        var a = Words(expected);
        var b = Words(actual);
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
            d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++)
            d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length] / (double)a.Length;
    }

    [SkippableTheory]
    [InlineData("af_heart", "Send the drone to the nearest asteroid and survey the iron.")]
    [InlineData("bf_emma", "The cargo container is almost full, so I am heading back to the base.")]
    [InlineData("am_michael", "Hydrogen tanks are almost empty. Landing gear is locked.")] // numbers: the next test
    public void Kokoro_to_parakeet_round_trip(string voice, string text)
    {
        NeedModels();
        var heard = Ears.Value.Transcribe(Speak(voice, text));
        Assert.True(ErrorRate(text, heard) <= 0.1, $"said \"{text}\", heard \"{heard}\"");
    }

    [SkippableFact]
    public void Numbers_units_and_unknown_words_are_spoken_not_skipped()
    {
        NeedModels();
        // sherpa's own lexicon frontend would drop "3.4", "kilometers", "12%" and "minutes" here: then every take
        // misses them. Kokoro's noise source makes each take a little different, and now and then one is misheard
        // (seen once in a full parallel run), so a word only fails the test when three takes in a row miss it.
        var takes = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var heard = Ears.Value.Transcribe(Speak("af_heart", "Drone two is 3.4 kilometers out, 12% fuel, back in 5 minutes."));
            if (AllSpoken(heard.ToLowerInvariant()))
                return;
            takes.Add(heard);
        }
        Assert.Fail("numbers or units missing in every take: " + string.Join(" / ", takes.Select(t => $"\"{t}\"")));

        static bool AllSpoken(string h) =>
            (h.Contains("3.4") || h.Contains("three point four")) && h.Contains("kilomet") &&
            (h.Contains("12") || h.Contains("twelve")) && (h.Contains("percent") || h.Contains('%')) && h.Contains("minute");
    }

    [SkippableFact]
    public void Silence_and_taps_are_nothing()
    {
        NeedModels();
        Assert.Equal("", Ears.Value.Transcribe(new float[16000]));
        Assert.Equal("", Ears.Value.Transcribe(Enumerable.Repeat(0.5f, 3000).ToArray())); // under 0.25 s
    }

    [SkippableFact]
    public void A_speech_to_text_folder_that_is_not_one_is_refused_before_native_code()
    {
        var dir = Directory.CreateTempSubdirectory("vesper-stt-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "encoder-model.int8.onnx"), "not sherpa's layout");
            var e = Assert.Throws<FileNotFoundException>(() => new ParakeetTranscriber(dir));
            Assert.Contains("not a sherpa-onnx transducer model folder", e.Message);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [SkippableFact]
    public void Every_symbol_she_produces_is_one_the_model_knows()
    {
        NeedModels();
        var tokens = Phonemizer.ReadTokens(Path.Combine(Tts, "tokens.txt"));
        foreach (var (lexicon, british) in new[] { ("lexicon-us-en.txt", false), ("lexicon-gb-en.txt", true) })
        {
            var p = Phonemizer.Load(Path.Combine(Tts, lexicon), british); // no filter: see what it makes
            var text = "Vesper's drones found 1,200 kg of platinum in 12 minutes; the 3rd asteroid, Krios-7, is "
                       + "450 m/s away at -5°. Quellbrook's LCD reads 85%! Thrusters re-routed... Stormbreakers "
                       + "launching. Zhenyas, Ophiuchus and the XR-7 can't wait.";
            var chunks = p.Phonemize(text);
            var unknown = string.Concat(chunks).Where(c => !tokens.Contains(c)).Distinct().ToArray();
            Assert.True(unknown.Length == 0, $"{lexicon}: unknown symbols {string.Join(" ", unknown.Select(c => $"U+{(int)c:X4}"))}");
            Assert.All(text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Trim(',', '.', ';', '!', '?'))
                .Where(w => w.Any(char.IsLetter)), w => Assert.NotEqual("", p.Lookup(w)));
        }
    }

    [SkippableFact]
    public async Task The_factory_loads_both_and_she_speaks_into_an_output_nobody_hears()
    {
        NeedModels();
        var output = new NullOutput();
        var log = new List<string>();
        var factory = new VoiceFactory(Store, m => { lock (log) log.Add(m); }, () => output);
        Assert.True(factory.TranscriberDownloaded && factory.VoiceDownloaded);
        Assert.Equal(54, factory.Voices().Count);
        Assert.Contains(factory.Voices(), v => v.Id == "af_heart" && v.Description == "American English, female");
        Assert.Contains(factory.Voices(), v => v.Id == "bm_george" && v.Description == "British English, male");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            factory.LoadSpeakerAsync("en-US-AvaNeural", "+0%", 1f, null, CancellationToken.None));

        var stages = new List<ModelStage>();
        var progress = new Progress(p => { lock (stages) stages.Add(p.Stage); });
        using var speaker = await factory.LoadSpeakerAsync("AF_HEART", "+8%", 1f, progress, CancellationToken.None);
        Assert.Equal("af_heart", speaker.Voice);
        Assert.True(output.IsOpen); // warmed up: the output is open before the first reply
        Assert.Equal([ModelStage.Load, ModelStage.Ready], stages);

        var speaking = new TaskCompletionSource();
        speaker.SpeakingChanged += on =>
        {
            if (on)
                speaking.TrySetResult();
        };
        speaker.Say("Docking complete.");
        var heard = new List<float>();
        var end = DateTime.UtcNow.AddSeconds(20);
        while (heard.Count < 24000 * 3 && DateTime.UtcNow < end)
        {
            heard.AddRange(output.Pull(2400)); // the sound card at real-time pace, roughly
            Thread.Sleep(20);
            if (!speaker.Busy && heard.Any(x => x != 0))
                break;
        }
        await speaking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Audio.Rms(heard.ToArray()) > 0.01);

        using var stt = await factory.LoadTranscriberAsync("", null, CancellationToken.None);
        var text = stt.Transcribe(Resampler.Convert(heard.ToArray(), 24000, 16000));
        Assert.Contains("docking", text.ToLowerInvariant());
    }

    sealed class Progress(Action<ModelProgress> report) : IProgress<ModelProgress>
    {
        public void Report(ModelProgress value) => report(value);
    }
}
