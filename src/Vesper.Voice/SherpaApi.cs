using System.Runtime.InteropServices;
using SherpaOnnx;

namespace Vesper.Voice;

/// <summary>
/// The few sherpa-onnx C functions called directly instead of through its C# classes: those classes keep the native
/// handle private and use it even when creation failed (NULL), which would be an access violation inside the game.
/// Here a NULL from a Create call becomes an exception. The config structs are sherpa's own public ones, so the
/// layout stays theirs.
/// </summary>
internal static class SherpaApi
{
    [DllImport(Native.Sherpa)]
    internal static extern nint SherpaOnnxCreateOfflineRecognizer(ref OfflineRecognizerConfig config);

    [DllImport(Native.Sherpa)]
    internal static extern void SherpaOnnxDestroyOfflineRecognizer(nint recognizer);

    [DllImport(Native.Sherpa)]
    internal static extern nint SherpaOnnxCreateOfflineStream(nint recognizer);

    [DllImport(Native.Sherpa)]
    internal static extern void SherpaOnnxDecodeOfflineStream(nint recognizer, nint stream);

    [DllImport(Native.Sherpa)]
    internal static extern nint SherpaOnnxCreateOfflineTts(ref OfflineTtsConfig config);

    [DllImport(Native.Sherpa)]
    internal static extern void SherpaOnnxDestroyOfflineTts(nint tts);

    [DllImport(Native.Sherpa)]
    internal static extern int SherpaOnnxOfflineTtsSampleRate(nint tts);

    [DllImport(Native.Sherpa)]
    internal static extern int SherpaOnnxOfflineTtsNumSpeakers(nint tts);

    [DllImport(Native.Sherpa, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint SherpaOnnxOfflineTtsGenerateWithConfig(nint tts,
        [MarshalAs(UnmanagedType.LPArray)] byte[] utf8Text, ref GenerationConfig config, ProgressCallback? callback,
        nint arg);

    [DllImport(Native.Sherpa)]
    internal static extern void SherpaOnnxDestroyOfflineTtsGeneratedAudio(nint audio);

    /// <summary>Called with each sentence's audio as it is ready; return 0 to stop generating.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ProgressCallback(nint samples, int n, float progress, nint arg);

    /// <summary>SherpaOnnxGenerationConfig (c-api.h); same layout as sherpa's internal
    /// OfflineTtsGenerationConfig.NativeStruct.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GenerationConfig
    {
        public float SilenceScale;
        public float Speed;
        public int Sid;
        public nint ReferenceAudio;
        public int ReferenceAudioLen;
        public int ReferenceSampleRate;
        [MarshalAs(UnmanagedType.LPStr)] public string ReferenceText;
        public int NumSteps;
        [MarshalAs(UnmanagedType.LPStr)] public string Extra;
        public nint PhonemeCodepoints;
        public nint PhonemeCodepointsLens;
        public int PhonemeCodepointsNumSentences;
        public nint Tokens;
        public nint TokensLens;
        public int TokensNumSentences;
    }
}
