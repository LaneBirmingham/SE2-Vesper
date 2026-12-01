using System.Runtime.InteropServices;
using System.Text;

namespace Vesper.Cli;

/// <summary>
/// Standard output and error as the Python vesper writes them: UTF-8 (a character that cannot be encoded becomes
/// "?", Python's errors="replace"), every "\n" written as the platform's line end (Python's text mode), and nothing
/// held back (each write goes out at once, so a watch loop shows up live). A real console gets UTF-16 through
/// WriteConsoleW, so names with accents show right whatever the console's code page.
/// </summary>
internal sealed class StdWriter : TextWriter
{
    static readonly Encoding Utf8 = Encoding.GetEncoding("utf-8", new EncoderReplacementFallback("?"), DecoderFallback.ReplacementFallback);

    readonly Stream? _stream;
    readonly IntPtr _console;
    readonly object _gate = new();

    StdWriter(Stream? stream, IntPtr console)
    {
        _stream = stream;
        _console = console;
        CoreNewLine = ['\n']; // translated to the platform's line end in Write
    }

    public override Encoding Encoding => Utf8;

    public static StdWriter Stdout() => Open(-11, Console.OpenStandardOutput);

    public static StdWriter Stderr() => Open(-12, Console.OpenStandardError);

    static StdWriter Open(int std, Func<Stream> stream)
    {
        if (OperatingSystem.IsWindows())
        {
            var h = GetStdHandle(std);
            if (h != IntPtr.Zero && h != new IntPtr(-1) && GetFileType(h) == 2 && GetConsoleMode(h, out _))
                return new StdWriter(null, h);
        }
        return new StdWriter(stream(), IntPtr.Zero);
    }

    public override void Write(char value) => Write(value.ToString());

    public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));

    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (Environment.NewLine != "\n") value = value.Replace("\n", Environment.NewLine);
        lock (_gate)
        {
            try
            {
                if (_stream is null)
                {
                    var s = value;
                    for (int i = 0; i < s.Length; i += 8192)
                    {
                        var part = s.Substring(i, Math.Min(8192, s.Length - i));
                        WriteConsoleW(_console, part, part.Length, out _, IntPtr.Zero);
                    }
                }
                else
                {
                    var bytes = Utf8.GetBytes(value);
                    _stream.Write(bytes);
                    _stream.Flush();
                }
            }
            catch (IOException)
            {
                // the reader went away (a closed pipe): Python's print would raise; the command's result stands
            }
        }
    }

    public override void Write(ReadOnlySpan<char> buffer) => Write(buffer.ToString());

    public override void WriteLine(string? value) => Write((value ?? "") + "\n");

    public override void WriteLine() => Write("\n");

    public override void Flush() => _stream?.Flush();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int std);

    [DllImport("kernel32.dll")]
    static extern int GetFileType(IntPtr h);

    [DllImport("kernel32.dll")]
    static extern bool GetConsoleMode(IntPtr h, out int mode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool WriteConsoleW(IntPtr h, string text, int count, out int written, IntPtr reserved);
}
