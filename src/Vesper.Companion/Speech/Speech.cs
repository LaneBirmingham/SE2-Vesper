namespace Vesper.Companion.Speech;

// The contract between the companion (Vesper.Companion, plain logic) and the speech engines (Vesper.Voice: NAudio,
// sherpa-onnx). The companion only sees these; tests use fakes. Python reference: src/se2_vesper/companion/voice.py.
// Change these only together with both sides (docs/csharp-port.md).

/// <summary>Where a model is on its way to ready, for the HUD and the settings page.</summary>
/// <param name="Model">"speech to text" or "voice".</param>
/// <param name="Stage">One of the <see cref="ModelStage"/> values.</param>
/// <param name="Done">Bytes downloaded so far (download stage), else 0.</param>
/// <param name="Total">Bytes to download (0 when unknown).</param>
/// <param name="Error">Why it failed (Failed stage).</param>
public sealed record ModelProgress(string Model, ModelStage Stage, long Done = 0, long Total = 0, string? Error = null);

public enum ModelStage { Download, Verify, Load, Ready, Failed }

/// <summary>
/// The microphone. The stream stays open while she runs (the first word is never clipped), but audio is kept only
/// between <see cref="Begin"/> and <see cref="End"/>, plus <see cref="PrerollSeconds"/> from before the press;
/// everything else is dropped as it arrives. At most <see cref="MaxTalkSeconds"/> is kept.
/// </summary>
public interface IMicrophone : IDisposable
{
    const int SampleRate = 16000;
    const double PrerollSeconds = 0.3;
    const int MaxTalkSeconds = 60;

    /// <summary>The device's name (the Windows default input unless a name was asked for).</summary>
    string Name { get; }

    /// <summary>RMS of the latest block (0..1), for the HUD's level meter. Updated whether or not recording.</summary>
    float Level { get; }

    bool Recording { get; }

    /// <summary>Opens the device stream. Throws when the device is gone.</summary>
    void Start();

    /// <summary>Push-to-talk pressed: keep audio from now on, starting with the pre-roll.</summary>
    void Begin();

    /// <summary>Push-to-talk released: waits about 0.12 s for the device's buffer (the last syllable), then returns
    /// what was kept as 16 kHz mono float samples (-1..1) and stops keeping audio.</summary>
    float[] End();
}

/// <summary>Speech to text (Parakeet TDT 0.6B v3 int8 on the CPU, about 0.1 s for a short phrase).</summary>
public interface ITranscriber : IDisposable
{
    /// <summary>16 kHz mono samples in, the text out ("" for silence). Thread-safe; one call at a time is enough.</summary>
    string Transcribe(float[] samples);
}

/// <summary>
/// Her voice: speaks queued sentences in order. Synthesis of the next sentence starts as soon as it is queued (so it
/// is ready before the current one ends); playback runs from one output stream that stays open (opening one can
/// cost up to a second on some devices). <see cref="Stop"/> cuts both off at once (push-to-talk and the skip key
/// interrupt her).
/// </summary>
public interface ISpeaker : IDisposable
{
    /// <summary>The voice id in use (a Kokoro speaker such as af_heart).</summary>
    string Voice { get; }

    /// <summary>Queued, synthesizing or playing.</summary>
    bool Busy { get; }

    /// <summary>0..1.5, applied while she plays (a change takes effect mid-sentence).</summary>
    float Volume { get; set; }

    /// <summary>Raised (on any thread) when she starts and stops making sound.</summary>
    event Action<bool>? SpeakingChanged;

    /// <summary>Speaking speed as the settings write it ("+8%", -50%..+100%), from the next sentence on.</summary>
    void SetRate(string rate);

    /// <summary>Queues one sentence (or the first clause of a reply). Text is cleaned for speech here
    /// (Python: <c>speakable</c>); nothing speakable is a no-op.</summary>
    void Say(string text);

    /// <summary>Drops everything queued, synthesizing and playing.</summary>
    void Stop();
}

/// <summary>Makes the speech parts from the settings. Models download on first use into
/// <c>%LOCALAPPDATA%/se2-vesper/models</c> (once, resumable, verified), reporting progress.</summary>
public interface IVoiceFactory
{
    /// <summary>Opens the microphone whose name contains <paramref name="device"/> (case-insensitive), or the
    /// Windows default for "". Throws <see cref="ArgumentException"/> when none matches.</summary>
    IMicrophone OpenMicrophone(string device);

    /// <summary>All input device names, for the settings page.</summary>
    IReadOnlyList<string> Microphones();

    /// <summary>Downloads (if needed) and loads speech to text. <paramref name="path"/>: a local model folder to use
    /// instead (settings <c>stt_path</c>), or "".</summary>
    Task<ITranscriber> LoadTranscriberAsync(string path, IProgress<ModelProgress>? progress, CancellationToken ct);

    /// <summary>Downloads (if needed) and loads her voice, warmed up (engine loaded, output open), so the first reply
    /// does not wait. Throws <see cref="ArgumentException"/> for an unknown voice id.</summary>
    Task<ISpeaker> LoadSpeakerAsync(string voice, string rate, float volume, IProgress<ModelProgress>? progress,
        CancellationToken ct);

    /// <summary>The voice ids she can use (Kokoro speakers), for the settings page and <c>vesper companion voices</c>.</summary>
    IReadOnlyList<VoiceInfo> Voices();

    /// <summary>True when the model is downloaded and verified (no network needed to load it).</summary>
    bool TranscriberDownloaded { get; }

    bool VoiceDownloaded { get; }
}

/// <param name="Id">af_heart, bf_emma...</param>
/// <param name="Description">"American English, female"...</param>
public sealed record VoiceInfo(string Id, string Description);
