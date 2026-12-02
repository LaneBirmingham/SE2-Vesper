using Vesper.Companion;
using Vesper.Companion.Input;

namespace SE2Vesper.Hosting;

/// <summary>
/// Her chat line on the game's own input (no game types here: Game\ChatInput.cs feeds it). While it is open the game
/// window's key messages come here instead of the game (the characters, and Enter, Esc, Backspace, Ctrl+V and the
/// other editing keys), and the game's keyboard reads as no key held, so W does not fly the ship while "what" is
/// typed. Alt combos (Alt+Tab, Alt+F4) still reach Windows. The game losing the focus closes the line. The mouse
/// stays the game's.
/// <para>Why not <see cref="TypeCapture"/>'s keyboard hook: from inside the game's process Windows never calls it.</para>
/// </summary>
public sealed class GameChatLine : ITypingLine
{
    public const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmChar = 0x0102, WmActivate = 0x0006, WmKillFocus = 0x0008;
    const int VkControl = 0x11, VkMenu = 0x12;

    static GameChatLine? _open;

    readonly Action<string, string> _onEvent;
    readonly int? _closeVk;
    readonly Func<int, bool> _keyHeld;
    readonly LineEditor _editor;
    int _openedAt;
    char _high; // the first half of a character outside the BMP, till its second half comes
    volatile bool _done;

    /// <param name="onEvent">edit, submit, cancel and the text; called on the game's window thread (hand it on).</param>
    /// <param name="closeVk">The chat key: a fresh press of it cancels the line.</param>
    /// <param name="keyHeld">Whether a key is held as the window thread's current message sees it (default GetKeyState).</param>
    /// <param name="paste">The clipboard's text (Ctrl+V).</param>
    public GameChatLine(Action<string, string> onEvent, int? closeVk, Func<int, bool>? keyHeld = null, Func<string>? paste = null)
    {
        _onEvent = onEvent;
        _closeVk = closeVk;
        _keyHeld = keyHeld ?? (vk => (GetKeyState(vk) & 0x8000) != 0);
        _editor = new LineEditor(closeVk, paste ?? Clipboard.ReadText);
    }

    /// <summary>Whether the game's hooks are in (the feature is on); without them the line cannot open.</summary>
    public static volatile bool Available;

    /// <summary>The line taking the keys now, or null.</summary>
    public static GameChatLine? Open => Volatile.Read(ref _open);

    public string Text => _editor.Text;

    public bool Start()
    {
        if (!Available) return false;
        _openedAt = Environment.TickCount;
        _done = false;
        Interlocked.Exchange(ref _open, this)?.Close(null); // one line at a time
        return true;
    }

    public void Stop() => Close(null);

    void Close(string? kind)
    {
        if (_done) return;
        _done = true;
        Interlocked.CompareExchange(ref _open, null, this);
        if (kind is not null) Emit(kind, _editor.Text);
    }

    void Emit(string kind, string text)
    {
        try
        {
            _onEvent(kind, text);
        }
        catch (Exception)
        {
            // never into the game's window procedure
        }
    }

    /// <summary>A key message for the game's window while the line is open. Returns true when the line took it (the
    /// game must not see it).</summary>
    /// <param name="msg">The window message.</param>
    /// <param name="wParam">Its wParam (the virtual key, or the character).</param>
    /// <param name="lParam">Its lParam (bit 30: the key was already down, an auto-repeat).</param>
    /// <param name="time">When the message was posted (GetMessageTime, ms like Environment.TickCount).</param>
    public bool Message(int msg, long wParam, long lParam, int time)
    {
        if (_done) return false;
        switch (msg)
        {
            case WmKeyDown:
            {
                var vk = (int)(wParam & 0xFF);
                var repeat = (lParam & (1L << 30)) != 0;
                // the press that opened the line (sent before it opened, or its auto-repeat) does not close it
                if (vk == _closeVk && (repeat || time - _openedAt < 0)) return true;
                var alt = _keyHeld(VkMenu);
                var ctrl = _keyHeld(VkControl) && !alt; // Ctrl+Alt is AltGr: its characters come as WM_CHAR
                var r = _editor.Key(vk, "", ctrl);
                if (r is "submit" or "cancel") Close(r);
                else if (r == "edit") Emit("edit", _editor.Text);
                return true;
            }
            case WmKeyUp:
                return true;
            case WmChar:
            {
                var c = (char)wParam;
                if (c < ' ' || c == '\x7f') return true; // Enter, Backspace, Esc, Ctrl+letter: handled as keys
                if (char.IsHighSurrogate(c))
                {
                    _high = c;
                    return true;
                }
                var s = char.IsLowSurrogate(c) ? (_high != 0 ? $"{_high}{c}" : "") : c.ToString();
                _high = '\0';
                if (s.Length > 0 && _editor.Insert(s) == "edit") Emit("edit", _editor.Text);
                return true;
            }
            case WmActivate when (wParam & 0xFFFF) == 0:
            case WmKillFocus:
                Close("cancel"); // Alt+Tabbed away: let go
                return false;
            default:
                return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern short GetKeyState(int vk);
}
