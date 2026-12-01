using System.Runtime.InteropServices;
using System.Text;

namespace Vesper.Companion.Input;

/// <summary>
/// The line being typed to her in game (Python: <c>chatline.LineEditor</c>). <see cref="Key"/> returns what happened:
/// "submit", "cancel", "edit" or "".
/// </summary>
public sealed class LineEditor(int? closeVk = null, Func<string>? paste = null)
{
    public const int MaxChars = 500;
    public const int VkBack = 0x08, VkTab = 0x09, VkReturn = 0x0D, VkEscape = 0x1B;

    public string Text { get; private set; } = "";

    public string Key(int vk, string ch = "", bool ctrl = false)
    {
        if (vk == VkReturn) return "submit";
        if (vk == VkEscape || (closeVk is { } c && vk == c)) return "cancel";
        if (vk == VkBack)
        {
            if (Text.Length == 0) return "";
            if (ctrl)
            {
                // a word at a time
                var t = Text.TrimEnd();
                var cut = t.LastIndexOf(' ');
                Text = cut >= 0 ? t[..(cut + 1)] : "";
            }
            else
            {
                Text = Text.Length >= 2 && char.IsSurrogatePair(Text[^2], Text[^1]) ? Text[..^2] : Text[..^1];
            }
            return "edit";
        }
        if (ctrl)
        {
            if (vk == 'V' && paste is not null) return Insert(Py.Squash(paste()));
            if (vk == 'U')
            {
                Text = ""; // clear the line
                return "edit";
            }
            return "";
        }
        if (vk == VkTab) return Insert(" ");
        return ch.Length > 0 ? Insert(ch) : "";
    }

    public string Insert(string s)
    {
        var clean = new StringBuilder();
        foreach (var c in s)
            if (c >= ' ' && c != '\x7f') clean.Append(c);
        if (clean.Length == 0) return "";
        Text = Py.Head(Text + clean, MaxChars);
        return "edit";
    }
}

/// <summary>
/// Typing to her in game (Python: <c>chatline.TypeCapture</c>): while the line is open, a low-level keyboard hook
/// (<c>WH_KEYBOARD_LL</c>, installed only then, on a thread of its own) turns key presses into text and swallows
/// them, so the game does not see them (W does not fly the ship while you type "what"). Releases always reach the
/// game, so a key held when the line opened is not left stuck down. Modifiers, Alt combos (Alt+Tab) and the Windows
/// keys pass through; if another window comes to the front, the line closes.
/// </summary>
public sealed class TypeCapture
{
    static readonly HashSet<int> Shifts = [0x10, 0xA0, 0xA1];
    static readonly HashSet<int> Ctrls = [0x11, 0xA2, 0xA3];
    static readonly HashSet<int> Alts = [0x12, 0xA4, 0xA5];
    static readonly HashSet<int> Pass = [0x14, 0x5B, 0x5C, 0x5D, 0x90, 0x91]; // caps/num/scroll lock, Windows keys
    const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkCapital = 0x14, VkPacket = 0xE7;

    readonly Action<string, string> _onEvent;
    readonly ulong? _onlyTag;
    readonly ManualResetEventSlim _ready = new();
    readonly HashSet<int> _mods = [];
    HookProc? _proc; // kept alive while hooked
    Thread? _thread;
    uint _tid;
    volatile bool _ok;
    volatile bool _done;
    IntPtr _target;
    IntPtr _layout;

    /// <param name="onEvent">edit/submit/cancel and the text, from the hook's thread (hand it on).</param>
    /// <param name="onlyTag">Tests: take only keys injected with this dwExtraInfo, leave real typing alone.</param>
    public TypeCapture(Action<string, string> onEvent, int? closeVk = null, ulong? onlyTag = null)
    {
        Editor = new LineEditor(closeVk, Clipboard.ReadText);
        _onEvent = onEvent;
        _onlyTag = onlyTag;
    }

    public LineEditor Editor { get; }

    public string Text => Editor.Text;

    /// <summary>Hooks the keyboard; false when it cannot (not Windows, or the hook was refused).</summary>
    public bool Start()
    {
        if (!OperatingSystem.IsWindows()) return false;
        _thread = new Thread(Run) { IsBackground = true, Name = "vesper-type" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
        return _ok;
    }

    public void Stop()
    {
        _done = true;
        if (_tid != 0) PostThreadMessageW(_tid, 0x0012, IntPtr.Zero, IntPtr.Zero); // WM_QUIT
    }

    void Finish(string kind)
    {
        if (_done) return;
        _done = true;
        Emit(kind, Editor.Text);
        Stop();
    }

    void Emit(string kind, string text)
    {
        try
        {
            _onEvent(kind, text);
        }
        catch (Exception)
        {
            // never let the hook fail
        }
    }

    string CharOf(int vk, int scan)
    {
        var state = new byte[256];
        if (_mods.Overlaps(Shifts)) state[VkShift] = 0x80;
        if ((GetKeyState(VkCapital) & 1) != 0) state[VkCapital] = 0x01;
        if (_mods.Overlaps(Ctrls) && _mods.Overlaps(Alts)) state[VkControl] = state[VkMenu] = 0x80; // AltGr
        var buf = new char[8];
        var n = ToUnicodeEx((uint)vk, (uint)scan, state, buf, buf.Length, 0x4, _layout); // 0x4: leave dead keys alone
        return n > 0 ? new string(buf, 0, n) : "";
    }

    IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code < 0 || _done) return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (_onlyTag is { } tag && (ulong)k.dwExtraInfo != tag) return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            var vk = (int)k.vkCode;
            var down = wParam == 0x0100 || wParam == 0x0104; // WM_KEYDOWN, WM_SYSKEYDOWN
            if (Shifts.Contains(vk) || Ctrls.Contains(vk) || Alts.Contains(vk))
            {
                if (down) _mods.Add(vk);
                else _mods.Remove(vk);
                return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            }
            if (!down || Pass.Contains(vk)) return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            if (_target != IntPtr.Zero && GetForegroundWindow() != _target)
            {
                Finish("cancel"); // Alt+Tabbed away: let go
                return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            }
            var ctrl = _mods.Overlaps(Ctrls);
            var alt = _mods.Overlaps(Alts);
            if (alt && !ctrl) return CallNextHookEx(IntPtr.Zero, code, wParam, lParam); // Alt+Tab, Alt+F4 belong to Windows
            string ch;
            if (vk == VkPacket) // text sent as characters (macro keys, on-screen keyboards)
                ch = k.scanCode is >= 0x20 and < 0xD800 ? ((char)k.scanCode).ToString() : "";
            else
                ch = ctrl && !alt ? "" : CharOf(vk, (int)k.scanCode);
            var r = Editor.Key(vk, ch, ctrl && !alt);
            if (r is "submit" or "cancel") Finish(r);
            else if (r == "edit") Emit("edit", Editor.Text);
            return 1; // the game never sees it
        }
        catch (Exception)
        {
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }
    }

    void Run()
    {
        var hook = IntPtr.Zero;
        try
        {
            _tid = GetCurrentThreadId();
            _target = GetForegroundWindow();
            _layout = _target != IntPtr.Zero ? GetKeyboardLayout(GetWindowThreadProcessId(_target, IntPtr.Zero)) : IntPtr.Zero;
            // modifiers already down when the line opened (their releases come through the hook)
            foreach (var vk in Shifts.Concat(Ctrls).Concat(Alts))
                if ((GetAsyncKeyState(vk) & 0x8000) != 0) _mods.Add(vk);
            _proc = Proc;
            hook = SetWindowsHookExW(13, _proc, GetModuleHandleW(null), 0); // WH_KEYBOARD_LL
            _ok = hook != IntPtr.Zero;
            _ready.Set();
            if (!_ok) return;
            while (!_done && GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception)
        {
            // no hook: the line is simply closed
        }
        finally
        {
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            _ready.Set();
        }
    }

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX, ptY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookExW(int idHook, HookProc proc, IntPtr hMod, uint threadId);

    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll")]
    static extern bool PostThreadMessageW(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr pid);

    [DllImport("user32.dll")]
    static extern IntPtr GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vk);

    [DllImport("user32.dll")]
    static extern short GetKeyState(int vk);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, [Out] char[] buf, int size, uint flags, IntPtr layout);
}

/// <summary>Reading the clipboard's text (Ctrl+V on the chat line).</summary>
public static class Clipboard
{
    public static string ReadText()
    {
        if (!OperatingSystem.IsWindows() || !OpenClipboard(IntPtr.Zero)) return "";
        try
        {
            var h = GetClipboardData(13); // CF_UNICODETEXT
            if (h == IntPtr.Zero) return "";
            var p = GlobalLock(h);
            if (p == IntPtr.Zero) return "";
            try
            {
                return Py.Head(Marshal.PtrToStringUni(p) ?? "", LineEditor.MaxChars);
            }
            finally
            {
                GlobalUnlock(h);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll")]
    static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    static extern IntPtr GetClipboardData(uint format);

    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalLock(IntPtr h);

    [DllImport("kernel32.dll")]
    static extern bool GlobalUnlock(IntPtr h);
}
