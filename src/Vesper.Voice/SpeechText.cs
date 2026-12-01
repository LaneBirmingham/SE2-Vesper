using System.Globalization;
using System.Text.RegularExpressions;

namespace Vesper.Voice;

/// <summary>Text and settings helpers ported from voice.py.</summary>
internal static partial class SpeechText
{
    /// <summary>What the voice should say: no markdown, no ids in brackets, no URLs (voice.py <c>speakable</c>,
    /// exactly).</summary>
    public static string Speakable(string text)
    {
        var t = Code().Replace(text ?? "", "$1");
        t = Markdown().Replace(t, "");
        t = Url().Replace(t, "");
        t = t.Replace(" m/s", " meters per second").Replace("km", " kilometers");
        return Spaces().Replace(t, " ").Trim();
    }

    /// <summary>edge-tts style "+8%" as a Kokoro speed factor (1.08), kept to 0.5..2 (voice.py <c>_speed</c>).</summary>
    public static float Speed(string? rate)
    {
        var m = Rate().Match(rate ?? "");
        if (!m.Success)
            return 1f;
        var pct = double.Parse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        return (float)Math.Clamp(1 + pct / 100, 0.5, 2.0);
    }

    [GeneratedRegex("`([^`]*)`")]
    private static partial Regex Code();

    [GeneratedRegex("[*_#>]+")]
    private static partial Regex Markdown();

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex Url();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\A\s*([+-]?[0-9]+(?:\.[0-9]+)?)\s*%\s*\z")]
    private static partial Regex Rate();
}
