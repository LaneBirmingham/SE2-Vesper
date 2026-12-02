using System.Globalization;
using System.Runtime.InteropServices;

namespace Vesper.Companion.Input;

/// <summary>Key names in the settings; <see cref="Prompts.KeysHelp"/> lists them.</summary>
public static class KeyNames
{
    static readonly Dictionary<string, int> Named = new()
    {
        ["MOUSE4"] = 0x05, ["MOUSE5"] = 0x06, ["XBUTTON1"] = 0x05, ["XBUTTON2"] = 0x06, ["MMB"] = 0x04, ["MOUSE3"] = 0x04,
        ["BACKSPACE"] = 0x08, ["TAB"] = 0x09, ["ENTER"] = 0x0D, ["PAUSE"] = 0x13, ["CAPSLOCK"] = 0x14, ["ESC"] = 0x1B,
        ["SPACE"] = 0x20, ["PAGEUP"] = 0x21, ["PAGEDOWN"] = 0x22, ["END"] = 0x23, ["HOME"] = 0x24, ["LEFT"] = 0x25,
        ["UP"] = 0x26, ["RIGHT"] = 0x27, ["DOWN"] = 0x28, ["INSERT"] = 0x2D, ["DELETE"] = 0x2E, ["SCROLLLOCK"] = 0x91,
        ["NUMLOCK"] = 0x90, ["LSHIFT"] = 0xA0, ["RSHIFT"] = 0xA1, ["LCTRL"] = 0xA2, ["RCTRL"] = 0xA3, ["LALT"] = 0xA4,
        ["RALT"] = 0xA5, ["SHIFT"] = 0x10, ["CTRL"] = 0x11, ["ALT"] = 0x12, ["BACKTICK"] = 0xC0, ["TILDE"] = 0xC0,
        ["NUMPADPLUS"] = 0x6B, ["NUMPADMINUS"] = 0x6D, ["NUMPADSTAR"] = 0x6A, ["NUMPADSLASH"] = 0x6F,
    };

    /// <summary>The Windows virtual key code of a key name. Throws <see cref="ArgumentException"/> for an unknown one.</summary>
    public static int VkCode(string name)
    {
        var n = name.Trim().ToUpperInvariant();
        if (Named.TryGetValue(n, out var vk)) return vk;
        if (n.StartsWith("VK_0X", StringComparison.Ordinal)
            && int.TryParse(n[5..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var raw)) return raw;
        if (n.Length == 1 && char.IsLetterOrDigit(n[0])) return n[0];
        if (n.Length > 1 && n[0] == 'F' && int.TryParse(n[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var f) && f is >= 1 and <= 24)
            return 0x6F + f;
        if (n.StartsWith("NUMPAD", StringComparison.Ordinal) && n.Length > 6
            && int.TryParse(n[6..], NumberStyles.None, CultureInfo.InvariantCulture, out var d)) return 0x60 + d;
        throw new ArgumentException($"unknown key {Py.Repr(name)} (see `vesper companion keys`)");
    }

    /// <summary>A binding: "LCTRL+F8" needs all of its keys held.</summary>
    public static int[] ParseBinding(string binding) => binding.Split('+').Select(VkCode).ToArray();
}

/// <summary>
/// Push-to-talk and the HUD keys, polled at 100 Hz with <c>GetAsyncKeyState</c> on a thread of its own: works while
/// the game has the focus and takes nothing from it. Calls
/// <c>onChange(name, down)</c> on every press and release. With <c>active</c>, a press counts only while it says
/// so (in the game: the game's window is in front); a release always counts, so nothing is left held.
/// </summary>
public sealed class KeyWatcher : IDisposable
{
    readonly Dictionary<string, List<int[]>> _bindings;
    readonly Action<string, bool> _onChange;
    readonly Func<bool>? _active;
    readonly TimeSpan _poll;
    readonly Dictionary<string, bool> _state;
    volatile bool _stop;
    Thread? _thread;

    /// <summary>Bindings by name ("ptt": ["F3"]). A binding with an unknown key is left out and reported in
    /// <see cref="Problems"/> (earlier versions stopped her there).</summary>
    public KeyWatcher(IReadOnlyDictionary<string, List<string>> bindings, Action<string, bool> onChange, TimeSpan? poll = null,
        Func<bool>? active = null)
    {
        _active = active;
        _bindings = [];
        foreach (var (name, keys) in bindings)
        {
            var combos = new List<int[]>();
            foreach (var b in keys)
            {
                try
                {
                    combos.Add(KeyNames.ParseBinding(b));
                }
                catch (ArgumentException e)
                {
                    Problems.Add($"{name}: {e.Message}");
                }
            }
            _bindings[name] = combos;
        }
        _onChange = onChange;
        _poll = poll ?? TimeSpan.FromMilliseconds(10);
        _state = _bindings.Keys.ToDictionary(k => k, _ => false);
    }

    public List<string> Problems { get; } = [];

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _thread is not null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "vesper-keys" };
        _thread.Start();
    }

    public void Stop() => _stop = true;

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(500);
    }

    static bool Held(int[] combo) => combo.All(vk => (GetAsyncKeyState(vk) & 0x8000) != 0);

    static bool Active(Func<bool> active)
    {
        try
        {
            return active();
        }
        catch (Exception)
        {
            return true; // when it cannot tell, the keys work as without it
        }
    }

    /// <summary>For <c>active</c>: whether the window in front belongs to this process (a game hosting her).</summary>
    public static bool ThisProcessInFront()
    {
        if (!OperatingSystem.IsWindows()) return true;
        var w = GetForegroundWindow();
        if (w == IntPtr.Zero) return false;
        GetWindowThreadProcessId(w, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    void Run()
    {
        // A raw thread: anything thrown here would end the process (the game), so nothing is let out.
        try
        {
            while (!_stop)
            {
                foreach (var (name, combos) in _bindings)
                {
                    var down = combos.Any(Held);
                    if (down == _state[name]) continue;
                    if (down && _active is { } active && !Active(active)) continue; // pressed in another window
                    _state[name] = down;
                    try
                    {
                        _onChange(name, down);
                    }
                    catch (Exception)
                    {
                        // a failing listener must not stop the keys (or, in the game, the game)
                    }
                }
                Thread.Sleep(_poll);
            }
        }
        catch (Exception)
        {
            // the keys stop; she still works by typing and the settings page
        }
    }

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vk);
}
