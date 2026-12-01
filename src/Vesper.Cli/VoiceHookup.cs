using Vesper.Companion.Speech;

namespace Vesper.Cli;

/// <summary>
/// The one place vesper.exe gets her microphone, speech to text and voice (Vesper.Voice). Everything else in the CLI
/// sees only <see cref="IVoiceFactory"/>.
/// </summary>
internal static class VoiceHookup
{
    /// <summary>The speech parts, or null where there are none (not Windows): she then works in text only.</summary>
    public static IVoiceFactory? Create(Action<string> log) =>
        OperatingSystem.IsWindows() ? new Vesper.Voice.VoiceFactory(log) : null;
}
