using SherpaOnnx;
using Vesper.Companion.Speech;

namespace Vesper.Voice;

/// <summary>Parakeet TDT 0.6B v3 (int8) through sherpa-onnx's offline transducer, on a few CPU threads (as fast as
/// all 16 cores, and the game keeps the rest).</summary>
internal sealed class ParakeetTranscriber : ITranscriber
{
    const int Rate = IMicrophone.SampleRate;

    readonly Lock _lock = new();
    nint _recognizer;

    /// <param name="dir">A folder with the sherpa-onnx export: encoder, decoder and joiner .onnx files (int8 or not)
    /// and tokens.txt.</param>
    public ParakeetTranscriber(string dir, int threads = 4)
    {
        if (!Directory.Exists(dir))
            throw new DirectoryNotFoundException($"speech-to-text model folder not found: {dir}");
        var tokens = Path.Combine(dir, "tokens.txt");
        string Part(string name) =>
            new[] { $"{name}.int8.onnx", $"{name}.onnx" }.Select(f => Path.Combine(dir, f)).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException(
                $"{dir} is not a sherpa-onnx transducer model folder: no {name}.int8.onnx or {name}.onnx "
                + "(it needs encoder, decoder, joiner and tokens.txt)");
        var encoder = Part("encoder");
        var decoder = Part("decoder");
        var joiner = Part("joiner");
        if (!File.Exists(tokens))
            throw new FileNotFoundException($"{dir} has no tokens.txt", tokens);

        Native.Ensure();
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = Rate;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = encoder;
        config.ModelConfig.Transducer.Decoder = decoder;
        config.ModelConfig.Transducer.Joiner = joiner;
        config.ModelConfig.Tokens = tokens;
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.Provider = "cpu";
        config.DecodingMethod = "greedy_search";
        _recognizer = SherpaApi.SherpaOnnxCreateOfflineRecognizer(ref config);
        if (_recognizer == 0)
            throw new InvalidOperationException($"sherpa-onnx could not load the speech-to-text model in {dir}");
    }

    public string Transcribe(float[] samples)
    {
        // voice.py: a tap of the key, or silence, is nothing (Parakeet would hallucinate a word or two)
        if (samples.Length < Rate * 0.25 || MaxAbs(samples) < 0.01f)
            return "";
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_recognizer == 0, this);
            var handle = SherpaApi.SherpaOnnxCreateOfflineStream(_recognizer);
            if (handle == 0)
                throw new InvalidOperationException("sherpa-onnx could not create a stream");
            using var stream = new OfflineStream(handle);
            stream.AcceptWaveform(Rate, samples);
            SherpaApi.SherpaOnnxDecodeOfflineStream(_recognizer, handle);
            return stream.Result.Text.Trim();
        }
    }

    static float MaxAbs(float[] a)
    {
        var m = 0f;
        foreach (var x in a)
            m = Math.Max(m, Math.Abs(x));
        return m;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_recognizer != 0)
                SherpaApi.SherpaOnnxDestroyOfflineRecognizer(_recognizer);
            _recognizer = 0;
        }
    }
}
