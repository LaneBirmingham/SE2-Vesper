using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Vesper.Companion.Speech;
using Vesper.Voice;

// Checks Vesper.Voice against the real models and devices without making a sound or opening the microphone (the
// user may be in game): audio goes to wav files or nowhere.
//
//   devices                         input/output devices and the native runtime
//   download [stt|voice|all]        fetch models into the models folder (SE2_VESPER_MODELS to redirect)
//   phonemes <text> [--voice id]    what Kokoro is given
//   say <text> --out f.wav [--voice id] [--rate +8%]
//   transcribe <f.wav>              Parakeet on a wav file
//   bench [--voice id]              load times, speech-to-text and voice timings, memory
//   manifest <repo> <revision>      Models.cs lines (size, sha256) for a HuggingFace repo at a revision

if (OperatingSystem.IsWindows())
    return await Smoke.Run(args);
Console.Error.WriteLine("Windows only");
return 2;

static class Smoke
{
    public static async Task<int> Run(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            return 2;
        Console.OutputEncoding = System.Text.Encoding.UTF8; // phonemes
        var cmd = args.FirstOrDefault() ?? "help";
        var rest = args.Skip(1).ToList();
        string Opt(string name, string fallback)
        {
            var i = rest.IndexOf(name);
            if (i < 0 || i + 1 >= rest.Count)
                return fallback;
            var v = rest[i + 1];
            rest.RemoveRange(i, 2);
            return v;
        }
        try
        {
            switch (cmd)
            {
                case "devices":
                    Devices();
                    return 0;
                case "download":
                    await Download(rest.FirstOrDefault() ?? "all");
                    return 0;
                case "phonemes":
                {
                    var voice = Opt("--voice", "af_heart");
                    using var k = new KokoroSynth(VoiceDir(), voice);
                    foreach (var s in k.Phonemes(string.Join(' ', rest)))
                        Console.WriteLine(s);
                    return 0;
                }
                case "say":
                {
                    var voice = Opt("--voice", "af_heart");
                    var rate = Opt("--rate", "+8%");
                    var outFile = Opt("--out", "say.wav");
                    using var k = new KokoroSynth(VoiceDir(), voice);
                    var audio = new List<float>();
                    var t = Stopwatch.StartNew();
                    k.Synth(string.Join(' ', rest), SpeechText.Speed(rate), pcm =>
                    {
                        audio.AddRange(pcm);
                        return true;
                    });
                    WriteWav(outFile, audio.ToArray(), k.SampleRate);
                    Console.WriteLine($"{outFile}: {audio.Count / (double)k.SampleRate:0.00} s of audio in {t.Elapsed.TotalSeconds:0.00} s");
                    return 0;
                }
                case "transcribe":
                {
                    using var stt = new ParakeetTranscriber(SttDir());
                    var samples = Microphone.ReadWav(rest[0]);
                    var t = Stopwatch.StartNew();
                    Console.WriteLine(stt.Transcribe(samples));
                    Console.WriteLine($"({samples.Length / 16000.0:0.00} s in {t.Elapsed.TotalMilliseconds:0} ms)");
                    return 0;
                }
                case "bench":
                    Bench(Opt("--voice", "af_heart"));
                    return 0;
                case "ttsperf":
                {
                    var threads = int.Parse(Opt("--threads", "4"), CultureInfo.InvariantCulture);
                    var dir = Opt("--dir", VoiceDir());
                    var t = Stopwatch.StartNew();
                    using var k = new KokoroSynth(dir, Opt("--voice", "af_heart"), threads);
                    Console.WriteLine($"load {t.ElapsedMilliseconds} ms, {threads} threads");
                    var text = rest.Count > 0 ? string.Join(' ', rest) : "Drone Scout-2 is 3.4 kilometers out.";
                    for (var i = 0; i < 4; i++)
                    {
                        t.Restart();
                        var n = 0;
                        k.Synth(text, 1f, pcm => { n += pcm.Length; return true; });
                        Console.WriteLine($"run {i}: {t.ElapsedMilliseconds} ms for {n / (double)k.SampleRate:0.00} s");
                    }
                    return 0;
                }
                case "manifest":
                    await Manifest(rest[0], rest[1]);
                    return 0;
                default:
                    Console.WriteLine("devices | download [stt|voice|all] | phonemes <text> | say <text> --out f.wav | "
                                      + "transcribe <f.wav> | bench | manifest <repo> <revision>");
                    return cmd == "help" ? 0 : 2;
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"{e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    static readonly ModelStore Store = new();

    static string SttDir() => Models.SpeechToText.PathOf(Store.Root);

    static string VoiceDir() => Models.Voice.PathOf(Store.Root);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void Devices()
    {
        var f = new VoiceFactory();
        Console.WriteLine("microphones: " + string.Join(" | ", f.Microphones()));
        using var e = new MMDeviceEnumerator();
        foreach (var (flow, label) in new[] { (DataFlow.Capture, "default input"), (DataFlow.Render, "default output") })
        {
            try
            {
                var d = e.GetDefaultAudioEndpoint(flow, Role.Console);
                Console.WriteLine($"{label}: {d.FriendlyName} ({MixFormat(d)})");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{label}: none ({ex.Message})");
            }
        }
        Console.WriteLine("models: " + Store.Root + $" (speech to text {(f.TranscriberDownloaded ? "ready" : "missing")}, "
                          + $"voice {(f.VoiceDownloaded ? "ready" : "missing")})");
        Console.WriteLine(VoiceDiagnostics.Describe());
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static WaveFormat MixFormat(MMDevice d)
    {
        using var client = d.CreateAudioClient();
        return client.MixFormat;
    }

    static async Task Download(string which)
    {
        ModelSpec[] specs = which switch
        {
            "stt" => [Models.SpeechToText],
            "voice" => [Models.Voice],
            _ => new[] { Models.SpeechToText, Models.Voice },
        };
        foreach (var m in specs)
        {
            var t = Stopwatch.StartNew();
            var last = "";
            var progress = new Progress<ModelProgress>(p =>
            {
                var line = p.Stage == ModelStage.Download && p.Total > 0
                    ? $"{p.Model}: {p.Done * 100.0 / p.Total:0}% ({p.Done / 1048576.0:0} of {p.Total / 1048576.0:0} MB)"
                    : $"{p.Model}: {p.Stage} {p.Error}";
                if (line != last)
                    Console.WriteLine(line);
                last = line;
            });
            var dir = await Store.EnsureAsync(m, progress, CancellationToken.None);
            Console.WriteLine($"{m.Label}: ready in {dir} ({m.TotalBytes / 1048576.0:0} MB, {t.Elapsed.TotalSeconds:0} s)");
        }
    }

    static void Bench(string voice)
    {
        Console.WriteLine($"RAM before: {Ram()}");
        var t = Stopwatch.StartNew();
        Console.WriteLine(VoiceDiagnostics.Describe());
        Console.WriteLine($"native libraries: {t.ElapsedMilliseconds} ms");

        t.Restart();
        using var stt = new ParakeetTranscriber(SttDir());
        Console.WriteLine($"speech to text load: {t.ElapsedMilliseconds} ms   RAM {Ram()}");

        t.Restart();
        using var k = new KokoroSynth(VoiceDir(), voice);
        var loaded = t.ElapsedMilliseconds;
        t.Restart();
        k.Synth("Ready.", 1f, _ => true);
        Console.WriteLine($"voice load: {loaded} ms (+ {t.ElapsedMilliseconds} ms warm-up)   RAM {Ram()}");

        // Time to the first sentence's audio, for a two-sentence reply.
        foreach (var reply in new[]
                 {
                     "Drone Scout-2 is 3.4 kilometers out. Heading back to dock now.",
                     "Uranium deposit found 850 meters below the ridge, about 12% richer than the last one.",
                 })
        {
            t.Restart();
            long first = -1;
            var total = 0;
            k.Synth(reply, 1.08f, pcm =>
            {
                if (first < 0)
                    first = t.ElapsedMilliseconds;
                total += pcm.Length;
                return true;
            });
            Console.WriteLine($"voice: first audio after {first} ms, {total / (double)k.SampleRate:0.0} s of speech in "
                              + $"{t.ElapsedMilliseconds} ms  \"{reply}\"");
        }

        // Speech to text on her own ~3 s phrase (24 kHz -> 16 kHz), as the round-trip test does.
        const string Phrase = "Send the drone to the nearest asteroid and survey the iron.";
        var audio = new List<float>();
        k.Synth(Phrase, 1f, pcm =>
        {
            audio.AddRange(pcm);
            return true;
        });
        var pcm16 = Resampler.Convert(audio.ToArray(), k.SampleRate, 16000);
        var times = new List<long>();
        var text = "";
        for (var i = 0; i < 5; i++)
        {
            t.Restart();
            text = stt.Transcribe(pcm16);
            times.Add(t.ElapsedMilliseconds);
        }
        times.Sort();
        Console.WriteLine($"speech to text: {pcm16.Length / 16000.0:0.0} s phrase in {times[2]} ms (median of 5, "
                          + $"first {times.Max()} ms): \"{text}\"");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine($"RAM after loading both: {Ram()}");
    }

    static string Ram()
    {
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        return $"working set {p.WorkingSet64 / 1048576} MB, private {p.PrivateMemorySize64 / 1048576} MB, "
               + $"managed {GC.GetTotalMemory(false) / 1048576} MB";
    }

    static void WriteWav(string path, float[] samples, int rate)
    {
        using var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 1));
        w.WriteSamples(samples, 0, samples.Length);
    }

    /// <summary>Prints Models.cs entries: size and sha256 of every file at that revision (LFS files from the API,
    /// small files downloaded and hashed).</summary>
    static async Task Manifest(string repo, string revision)
    {
        using var http = new HttpClient();
        var tree = await http.GetFromJsonAsync<JsonElement>($"https://huggingface.co/api/models/{repo}/tree/{revision}");
        foreach (var e in tree.EnumerateArray())
        {
            if (e.GetProperty("type").GetString() != "file")
                continue;
            var path = e.GetProperty("path").GetString()!;
            var size = e.GetProperty("size").GetInt64();
            string sha;
            if (e.TryGetProperty("lfs", out var lfs))
                sha = lfs.GetProperty("oid").GetString()!;
            else
            {
                var bytes = await http.GetByteArrayAsync($"https://huggingface.co/{repo}/resolve/{revision}/{path}");
                sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            }
            Console.WriteLine($"new(\"{path}\", {size.ToString(CultureInfo.InvariantCulture)}, \"{sha}\"),");
        }
    }
}
