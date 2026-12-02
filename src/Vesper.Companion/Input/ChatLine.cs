using System.Runtime.InteropServices;
using System.Text;

namespace Vesper.Companion.Input;

/// <summary>
/// The line being typed to her in game. <see cref="Key"/> returns what happened:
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
/// The chat line while it is open: something that takes the keyboard from the game and reports what is typed as
/// events (edit, submit, cancel, <see cref="TypeCapture.Lost"/>, with the text). <see cref="TypeCapture"/> takes it
/// with a keyboard hook (a separate process: <c>vesper companion run</c>); the game plugin takes it through the
/// game's own input.
/// </summary>
public interface ITypingLine
{
    /// <summary>Starts taking the keys; false when it cannot (the line stays closed).</summary>
    bool Start();

    /// <summary>Gives the keys back (no event).</summary>
    void Stop();

    /// <summary>What is typed so far.</summary>
    string Text { get; }
}

/// <summary>
/// Typing to her from outside the game's process: while the line is open, a low-level keyboard hook
/// (<c>WH_KEYBOARD_LL</c>, installed only then, on a thread of its own) turns key presses into text and swallows
/// them, so the game does not see them (W does not fly the ship while you type "what"). Releases always reach the
/// game, so a key held when the line opened is not left stuck down. Modifiers, Alt combos (Alt+Tab) and the Windows
/// keys pass through; if another window comes to the front, the line closes.
/// <para>Windows removes a low-level hook that answers too slowly, without a word. The hook's thread watches for
/// that: a key the keyboard state shows going down that the hook never saw means the hook is gone, and the line closes
/// (<see cref="Lost"/>) instead of staying open with the keys going to the game.</para>
/// <para>Not for inside the game: a hook installed from the game's own process is never called (seen with Space
/// Engineers 2 4.0: the hook installs, the keys go on to the game), so the plugin uses the game's input instead.</para>
/// </summary>
public sealed class TypeCapture : ITypingLine
{
    /// <summary>The event when the line closed without the player: the hook was taken away or its thread ended.</summary>
    public const string Lost = "lost";

    static readonly HashSet<int> Shifts = [0x10, 0xA0, 0xA1];
    static readonly HashSet<int> Ctrls = [0x11, 0xA2, 0xA3];
    static readonly HashSet<int> Alts = [0x12, 0xA4, 0xA5];
    static readonly HashSet<int> Pass = [0x14, 0x5B, 0x5C, 0x5D, 0x90, 0x91]; // caps/num/scroll lock, Windows keys
    const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkCapital = 0x14, VkPacket = 0xE7;
    const uint WmTimer = 0x0113, WmQuit = 0x0012;
    const uint WatchEveryMs = 100;

    readonly Action<string, string> _onEvent;
    readonly ulong? _onlyTag;
    readonly ManualResetEventSlim _ready = new();
    readonly HashSet<int> _mods = [];
    readonly bool[] _wasDown = new bool[256];
    HookProc? _proc; // kept alive while hooked
    Thread? _thread;
    volatile uint _tid;
    volatile bool _ok;
    volatile bool _done;
    long _lastHook; // when the hook last saw a key (Environment.TickCount64)
    long _unseenSince = -1; // a key went down that the hook did not see, at this tick
    IntPtr _target;
    IntPtr _layout;

    /// <param name="onEvent">edit/submit/cancel/lost and the text, from the hook's thread (hand it on).</param>
    /// <param name="onlyTag">Tests: take only keys injected with this dwExtraInfo, leave real typing alone.</param>
    public TypeCapture(Action<string, string> onEvent, int? closeVk = null, ulong? onlyTag = null)
    {
        Editor = new LineEditor(closeVk, Clipboard.ReadText);
        _onEvent = onEvent;
        _onlyTag = onlyTag;
    }

    public LineEditor Editor { get; }

    public string Text => Editor.Text;

    /// <summary>How long <see cref="Start"/> waits for the hook (tests shorten it).</summary>
    internal TimeSpan StartWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Installs the hook; a zero handle when refused (tests stand in for SetWindowsHookEx).</summary>
    internal Func<HookProc, IntPtr> InstallHook { get; init; } = proc => SetWindowsHookExW(13, proc, GetModuleHandleW(null), 0); // WH_KEYBOARD_LL

    /// <summary>Removes it (tests stand in for UnhookWindowsHookEx).</summary>
    internal Action<IntPtr> RemoveHook { get; init; } = h => UnhookWindowsHookEx(h);

    /// <summary>Whether a key is down now (tests stand in for GetAsyncKeyState).</summary>
    internal Func<int, bool> KeyDown { get; init; } = vk => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>How long a key press may go unseen by the hook before the line counts it as lost.</summary>
    internal TimeSpan LostAfter { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Hooks the keyboard; false when it cannot (not Windows, the hook was refused, or it did not come within
    /// <see cref="StartWait"/>: then it never comes, a late one is taken off at once).</summary>
    public bool Start()
    {
        if (!OperatingSystem.IsWindows()) return false;
        _thread = new Thread(Run) { IsBackground = true, Name = "vesper-type" };
        _thread.Start();
        if (_ready.Wait(StartWait) && _ok) return true;
        Stop(); // given up: a hook installed after this point sees _done and comes off (Run)
        return false;
    }

    public void Stop()
    {
        _done = true;
        if (_tid is var tid and not 0) PostThreadMessageW(tid, WmQuit, IntPtr.Zero, IntPtr.Zero);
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

    /// <summary>The hook saw a key at <paramref name="now"/>: it is alive.</summary>
    internal void HookSaw(long now) => Interlocked.Exchange(ref _lastHook, now);

    /// <summary>Every <see cref="WatchEveryMs"/> on the hook's thread: a key the keyboard state shows going down that
    /// the hook did not see means Windows took the hook away (a low-level hook sees every key press before the
    /// keyboard state does, and the check runs on the hook's own thread, so a live hook has always had its turn).
    /// Not at the first unseen press: only once one has stayed unseen for <see cref="LostAfter"/>.</summary>
    internal void Watch(long now)
    {
        if (_done) return;
        var fresh = false;
        for (var vk = 0x08; vk < 256; vk++) // from Backspace: the mouse buttons are not the keyboard hook's
        {
            var down = KeyDown(vk);
            if (down && !_wasDown[vk]) fresh = true;
            _wasDown[vk] = down;
        }
        var last = Interlocked.Read(ref _lastHook);
        if (_unseenSince >= 0 && last >= _unseenSince) _unseenSince = -1; // seen after all
        if (fresh && _unseenSince < 0 && last < now - WatchEveryMs * 2) _unseenSince = now;
        if (_unseenSince >= 0 && now - _unseenSince >= LostAfter.TotalMilliseconds) Finish(Lost);
    }

    IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            HookSaw(Environment.TickCount64);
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
        var timer = UIntPtr.Zero;
        try
        {
            // This thread's message queue exists from here on, so the WM_QUIT Stop posts once it knows the thread
            // is never lost (a message posted to a thread without a queue is dropped).
            PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);
            _tid = GetCurrentThreadId();
            if (_done) return; // Start gave up before this thread ran
            _target = GetForegroundWindow();
            _layout = _target != IntPtr.Zero ? GetKeyboardLayout(GetWindowThreadProcessId(_target, IntPtr.Zero)) : IntPtr.Zero;
            // modifiers already down when the line opened (their releases come through the hook), and every key held
            // now (not a press the hook missed)
            for (var vk = 0x08; vk < 256; vk++)
            {
                _wasDown[vk] = KeyDown(vk);
                if (_wasDown[vk] && (Shifts.Contains(vk) || Ctrls.Contains(vk) || Alts.Contains(vk))) _mods.Add(vk);
            }
            HookSaw(Environment.TickCount64);
            _proc = Proc;
            hook = InstallHook(_proc);
            _ok = hook != IntPtr.Zero;
            // Start gave up while the hook was coming: it comes off at once (finally), never left swallowing keys
            if (!_ok || _done) return;
            _ready.Set();
            timer = SetTimer(IntPtr.Zero, UIntPtr.Zero, WatchEveryMs, IntPtr.Zero);
            while (!_done && GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WmTimer && msg.hwnd == IntPtr.Zero)
                {
                    Watch(Environment.TickCount64);
                    continue;
                }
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
            if (timer != UIntPtr.Zero) KillTimer(IntPtr.Zero, timer);
            if (hook != IntPtr.Zero) RemoveHook(hook);
            _ready.Set();
            // ended without the player or Stop closing it (a failed message loop): say so, never a line left open
            if (_ok) Finish(Lost);
        }
    }

    internal delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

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
    static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll")]
    static extern bool PostThreadMessageW(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint elapse, IntPtr func);

    [DllImport("user32.dll")]
    static extern bool KillTimer(IntPtr hwnd, UIntPtr id);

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
