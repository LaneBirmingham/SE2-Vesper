using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using SE2Vesper.Hosting;

namespace SE2Vesper.Game;

/// <summary>
/// The "Vesper chat line" feature's hooks (<see cref="Hooks"/>): while her chat line is open
/// (<see cref="GameChatLine.Open"/>) the game window's key messages go to it, and the game's keyboard reads as no key
/// held.
/// <list type="bullet">
/// <item><c>SharpDX.MessageFilterHook.WndProc</c>: the game window's subclassed window procedure. It runs the game
/// form's PreFilterMessage (which swallows WM_KEYDOWN) and passes WM_CHAR on to the game's text input.</item>
/// <item><c>KeyboardDevice.Update(KeyboardState device)</c>: the game's keyboard state, read from DirectInput each
/// frame (VRage.Platform.Windows).</item>
/// </list>
/// Both cost a static read or two while the line is closed.
/// </summary>
internal static class ChatInput
{
    public const string WndProcType = "SharpDX.MessageFilterHook, SharpDX.Desktop";
    public const string KeyboardType = "Keen.VRage.Platform.Windows.Input.KeyboardDevice, VRage.Platform.Windows";
    public const string KeyboardStateType = "SharpDX.DirectInput.KeyboardState, SharpDX.DirectInput";

    private static MethodInfo? _pressedKeys;

    /// <summary>Resolves what the keyboard hook needs; returns what is missing.</summary>
    public static IEnumerable<string> Prepare()
    {
        var state = Type.GetType(KeyboardStateType);
        _pressedKeys = state?.GetProperty("PressedKeys", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
        if (_pressedKeys is null || !typeof(IList).IsAssignableFrom(_pressedKeys.ReturnType))
            yield return $"{KeyboardStateType}.PressedKeys (a list)";
    }

    /// <summary>Harmony prefix on the game window's procedure (its window thread).</summary>
    private static bool BeforeWndProc(int msg, IntPtr wParam, IntPtr lParam, ref IntPtr __result)
    {
        var line = GameChatLine.Open;
        if (line is null)
            return true;
        try
        {
            if (!line.Message(msg, (long)wParam, (long)lParam, GetMessageTime()))
                return true;
            __result = IntPtr.Zero;
            return false; // the line took it: the game never sees it
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>Harmony prefix on the game's keyboard update: no key is held while the line is open (a key held when
    /// it opened reads as released, so nothing sticks), and the key that closed it stays hidden till it is released
    /// (<see cref="GameChatLine.FilterKeyboard"/>).</summary>
    private static void BeforeKeyboardUpdate(object device)
    {
        if (!GameChatLine.FiltersKeyboard || _pressedKeys is null)
            return;
        try
        {
            if (_pressedKeys.Invoke(device, null) is IList pressed)
                GameChatLine.FilterKeyboard(pressed);
        }
        catch (Exception)
        {
            // the game's keys work as usual
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetMessageTime();
}
