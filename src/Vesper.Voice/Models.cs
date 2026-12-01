namespace Vesper.Voice;

/// <summary>One file of a model: its name in the model folder (and the repository), size and sha256.</summary>
internal sealed record ModelFile(string Name, long Size, string Sha256);

/// <summary>
/// A model as downloaded: <see cref="Folder"/> under the models folder holds <see cref="Files"/>, fetched one by one
/// from the HuggingFace repository <see cref="Repo"/> at the pinned <see cref="Revision"/> (so the hashes below can
/// never go stale). The repositories are sherpa-onnx's own mirrors of its GitHub release archives, so no .tar.bz2 has
/// to be unpacked here.
/// </summary>
internal sealed record ModelSpec(string Label, string Folder, string Repo, string Revision, ModelFile[] Files)
{
    public long TotalBytes => Files.Sum(f => f.Size);

    public string PathOf(string root) => Path.Combine(root, Folder);
}

/// <summary>The models Vesper uses. Regenerate a file list with the smoke tool: <c>Vesper.Voice.Smoke manifest
/// &lt;repo&gt; &lt;revision&gt;</c>.</summary>
internal static class Models
{
    /// <summary>Parakeet TDT 0.6B v3 (int8), the NeMo transducer the Python version ran through onnx-asr.</summary>
    public static readonly ModelSpec SpeechToText = new(
        "speech to text",
        "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8",
        "csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8",
        "ed5d745623472f97cfc2e6c2916ee248798fc5a8",
        [
            new("encoder.int8.onnx", 652282294, "1afbe69c1ffdabee94755f42e4daf1d93549131a3da11356bda84fcef0f2c479"),
            new("decoder.int8.onnx", 11845274, "0222a86147299d4dee90edf95b6d13827edb42ad8b7c9cf0b2582f030937c0b5"),
            new("joiner.int8.onnx", 6355277, "cbd02f3696e9944970111fb439d9c3fd365a80374565f13f2b9c7007d253fc98"),
            new("tokens.txt", 93939, "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d"),
        ]);

    /// <summary>Kokoro 82M v1.0 (int8), 54 voices. Only the English lexicons: sherpa-onnx 2.x reads words through a
    /// lexicon (no espeak-ng), and Vesper builds the phonemes herself (<see cref="Phonemizer"/>).</summary>
    public static readonly ModelSpec Voice = new(
        "voice",
        "kokoro-int8-multi-lang-v1_0",
        "csukuangfj/kokoro-int8-multi-lang-v1_0",
        "57adb37fc0e8d4bd430cfc1b8f8c2294945b9af2",
        [
            new("model.int8.onnx", 114202993, "75635ea3b85a32d00094dcdd61a258aba87c160f7c264c304a7b3ae9d734195e"),
            new("voices.bin", 28200960, "1c5a5b983d3d50d8586d437a51f3faa2da7919ce76a013c081e65671a3447c29"),
            new("tokens.txt", 687, "6ebb6bb288f20f3ae8d004d3c2ca27697da27c037d75e81a60e2a6a663f95425"),
            new("lexicon-us-en.txt", 5956885, "7daaab53a181be9885b853a8582bf1838186317e5dadacbcef9c426d6fa0da14"),
            new("lexicon-gb-en.txt", 6366635, "c4cbb37316f62210dff52718a7afcaae24f50c032cc75ab47ae67b831d1049e7"),
        ]);
}
