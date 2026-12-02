using System.Diagnostics;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using Vesper.Companion.Speech;

namespace Vesper.Voice;

/// <summary>
/// The speech parts for the companion (Vesper.Companion.Speech): WASAPI microphone and output, Parakeet speech to
/// text and the Kokoro voice through sherpa-onnx, models downloaded on first use.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VoiceFactory : IVoiceFactory
{
    const int Threads = 4; // leave the game its cores

    readonly ModelStore _store;
    readonly Action<string> _log;
    readonly Func<IAudioOutput> _output;

    /// <param name="log">Lines for the companion's log (device changes, voice errors).</param>
    /// <param name="modelsDir">Where models live; default <c>%LOCALAPPDATA%\se2-vesper\models</c> or
    /// <c>SE2_VESPER_MODELS</c>.</param>
    public VoiceFactory(Action<string>? log = null, string? modelsDir = null)
        : this(new ModelStore(modelsDir), log)
    {
    }

    /// <param name="output">Where her voice goes (tests: a <see cref="NullOutput"/>).</param>
    internal VoiceFactory(ModelStore store, Action<string>? log, Func<IAudioOutput>? output = null)
    {
        _store = store;
        _log = log ?? (_ => { });
        _output = output ?? (() => new WasapiOutput(_log));
    }

    /// <summary>The models folder in use.</summary>
    public string ModelsDir => _store.Root;

    public IMicrophone OpenMicrophone(string device)
    {
        MMDevice? found = null;
        if (!string.IsNullOrWhiteSpace(device))
        {
            using var devices = new MMDeviceEnumerator();
            found = devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                        .FirstOrDefault(d => d.FriendlyName.Contains(device.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"no microphone matching '{device}'", nameof(device));
        }
        return new Microphone(new WasapiCaptureSource(found, _log));
    }

    public IReadOnlyList<string> Microphones()
    {
        using var devices = new MMDeviceEnumerator();
        return devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Select(d => d.FriendlyName).ToList();
    }

    public bool TranscriberDownloaded => _store.IsReady(Models.SpeechToText);

    public bool VoiceDownloaded => _store.IsReady(Models.Voice);

    public IReadOnlyList<VoiceInfo> Voices() => KokoroVoices.All;

    public async Task<ITranscriber> LoadTranscriberAsync(string path, IProgress<ModelProgress>? progress,
        CancellationToken ct)
    {
        var m = Models.SpeechToText;
        string dir;
        if (string.IsNullOrWhiteSpace(path))
        {
            dir = await _store.EnsureAsync(m, progress, ct).ConfigureAwait(false);
        }
        else
        {
            // Only a verified copy of the pinned model: anything else can make sherpa-onnx end the game's process.
            dir = path.Trim();
            progress?.Report(new ModelProgress(m.Label, ModelStage.Verify));
            try
            {
                await _store.VerifyCopyAsync(m, dir, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                var why = $"{e.Message} (stt_path must be a copy of the model Vesper downloads; leave it empty to use hers)";
                progress?.Report(new ModelProgress(m.Label, ModelStage.Failed, Error: why));
                throw new ArgumentException(why, nameof(path), e);
            }
        }
        return await LoadAsync(m.Label, progress, ct, () =>
        {
            var t = Stopwatch.StartNew();
            var stt = new ParakeetTranscriber(dir, Threads);
            _log($"speech to text: Parakeet TDT 0.6B v3 loaded in {t.Elapsed.TotalSeconds:0.0} s ({dir})");
            return (ITranscriber)stt;
        }).ConfigureAwait(false);
    }

    public async Task<ISpeaker> LoadSpeakerAsync(string voice, string rate, float volume,
        IProgress<ModelProgress>? progress, CancellationToken ct)
    {
        if (KokoroVoices.SpeakerId(voice) < 0)
            throw new ArgumentException($"unknown voice '{voice}' (vesper companion voices lists them)", nameof(voice));
        var id = KokoroVoices.All[KokoroVoices.SpeakerId(voice)].Id;
        var m = Models.Voice;
        var dir = await _store.EnsureAsync(m, progress, ct).ConfigureAwait(false);
        return await LoadAsync(m.Label, progress, ct, () =>
        {
            var t = Stopwatch.StartNew();
            var synth = new KokoroSynth(dir, id, Threads);
            try
            {
                synth.Synth("Ready.", 1f, _ => true); // the first run pays for graph setup
                var speaker = new Speaker(id, synth, _output(), rate, volume, _log);
                speaker.Warm();
                _log($"voice: Kokoro {id} loaded in {t.Elapsed.TotalSeconds:0.0} s");
                return (ISpeaker)speaker;
            }
            catch
            {
                synth.Dispose();
                throw;
            }
        }).ConfigureAwait(false);
    }

    /// <summary>Loads on a worker thread (seconds of native work), reporting Load, then Ready or Failed.</summary>
    static async Task<T> LoadAsync<T>(string label, IProgress<ModelProgress>? progress, CancellationToken ct,
        Func<T> load)
    {
        ct.ThrowIfCancellationRequested();
        progress?.Report(new ModelProgress(label, ModelStage.Load));
        try
        {
            var result = await Task.Run(load, ct).ConfigureAwait(false);
            progress?.Report(new ModelProgress(label, ModelStage.Ready));
            return result;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            progress?.Report(new ModelProgress(label, ModelStage.Failed, Error: e.Message));
            throw;
        }
    }
}
