using Vesper.Companion.Speech;

namespace Vesper.Voice;

/// <summary>
/// Kokoro v1.0's 54 voices in kokoro-int8-multi-lang-v1_0, in speaker id order (sherpa-onnx's documentation of the
/// model: https://k2-fsa.github.io/sherpa/onnx/tts/pretrained_models/kokoro.html). The id's first letter is the
/// voice's language, the second f/m. She always speaks English: the British voices with the British lexicon, every
/// other one with the American lexicon (so the non-English voices have an accent), as the Python version did.
/// </summary>
internal static class KokoroVoices
{
    public const string Default = "af_heart";

    static readonly string[] Ids =
    [
        "af_alloy", "af_aoede", "af_bella", "af_heart", "af_jessica", "af_kore", "af_nicole", "af_nova", "af_river",
        "af_sarah", "af_sky", "am_adam", "am_echo", "am_eric", "am_fenrir", "am_liam", "am_michael", "am_onyx",
        "am_puck", "am_santa", "bf_alice", "bf_emma", "bf_isabella", "bf_lily", "bm_daniel", "bm_fable", "bm_george",
        "bm_lewis", "ef_dora", "em_alex", "ff_siwis", "hf_alpha", "hf_beta", "hm_omega", "hm_psi", "if_sara",
        "im_nicola", "jf_alpha", "jf_gongitsune", "jf_nezumi", "jf_tebukuro", "jm_kumo", "pf_dora", "pm_alex",
        "pm_santa", "zf_xiaobei", "zf_xiaoni", "zf_xiaoxiao", "zf_xiaoyi", "zm_yunjian", "zm_yunxi", "zm_yunxia",
        "zm_yunyang", "em_santa",
    ];

    static readonly Dictionary<char, string> Languages = new()
    {
        ['a'] = "American English", ['b'] = "British English", ['e'] = "Spanish", ['f'] = "French", ['h'] = "Hindi",
        ['i'] = "Italian", ['j'] = "Japanese", ['p'] = "Brazilian Portuguese", ['z'] = "Mandarin Chinese",
    };

    public static readonly IReadOnlyList<VoiceInfo> All = Ids.Select(id => new VoiceInfo(id, Describe(id))).ToList();

    static string Describe(string id)
    {
        var language = Languages[id[0]];
        var gender = id[1] == 'f' ? "female" : "male";
        return id[0] is 'a' or 'b' ? $"{language}, {gender}" : $"{language}, {gender} (English with an accent)";
    }

    /// <summary>The speaker id for a voice (case-insensitive), or -1.</summary>
    public static int SpeakerId(string voice) =>
        Array.FindIndex(Ids, id => string.Equals(id, voice?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static bool IsBritish(string voice) => voice.TrimStart().StartsWith('b') || voice.TrimStart().StartsWith('B');
}
