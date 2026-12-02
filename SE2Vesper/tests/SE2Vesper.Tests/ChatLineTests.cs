using SE2Vesper.Hosting;

namespace SE2Vesper.Tests;

/// <summary>
/// Her chat line on the game's input (<see cref="GameChatLine"/>): the key messages the game window's procedure hands
/// it, as Game\ChatInput.cs does, and what she gets. One class: the open line is process-wide.
/// </summary>
public class ChatLineTests
{
    const int PageUp = 0x21, Enter = 0x0D, Esc = 0x1B, Back = 0x08, KeyW = 'W', KeyU = 'U';
    const long Repeat = 1L << 30;

    sealed class Rig
    {
        public readonly List<(string Kind, string Text)> Events = [];
        public readonly HashSet<int> Held = [];
        public readonly GameChatLine Line;

        public Rig(int? closeVk = PageUp, string clipboard = "")
        {
            GameChatLine.Available = true;
            Line = new GameChatLine((k, t) => Events.Add((k, t)), closeVk, vk => Held.Contains(vk), () => clipboard);
        }

        public bool Key(int vk, long lParam = 0, int? time = null) =>
            Line.Message(GameChatLine.WmKeyDown, vk, lParam, time ?? Environment.TickCount + 5);

        public void Type(string s)
        {
            foreach (var c in s)
            {
                Key(char.ToUpperInvariant(c)); // a printable key does nothing itself: its WM_CHAR types
                Assert.True(Line.Message(GameChatLine.WmChar, c, 0, Environment.TickCount));
            }
        }
    }

    [Fact]
    public void Typed_text_comes_as_edits_and_enter_sends_it()
    {
        var r = new Rig();
        Assert.True(r.Line.Start());
        Assert.Same(r.Line, GameChatLine.Open);
        r.Type("hi there");
        Assert.Equal(("edit", "hi there"), r.Events[^1]);
        Assert.True(r.Key(Back));
        Assert.Equal(("edit", "hi ther"), r.Events[^1]);
        Assert.True(r.Line.Message(GameChatLine.WmKeyUp, KeyW, 0, 0)); // releases are the line's too
        Assert.True(r.Key(Enter));
        Assert.Equal(("submit", "hi ther"), r.Events[^1]);
        Assert.Null(GameChatLine.Open); // the game has its keys back
        Assert.False(r.Key(KeyW)); // and a closed line takes nothing
    }

    [Fact]
    public void Esc_cancels_and_Ctrl_U_clears()
    {
        var r = new Rig();
        r.Line.Start();
        r.Type("abc");
        r.Held.Add(0x11);
        Assert.True(r.Key(KeyU));
        Assert.Equal(("edit", ""), r.Events[^1]);
        // Ctrl+letter's WM_CHAR is a control character: not typed
        Assert.True(r.Line.Message(GameChatLine.WmChar, 0x15, 0, Environment.TickCount));
        Assert.Equal(("edit", ""), r.Events[^1]);
        r.Held.Clear();
        Assert.True(r.Key(Esc));
        Assert.Equal(("cancel", ""), r.Events[^1]);
        Assert.Null(GameChatLine.Open);
    }

    [Fact]
    public void Ctrl_V_pastes_one_line()
    {
        var r = new Rig(clipboard: "fly to\r\nthe rock");
        r.Line.Start();
        r.Held.Add(0x11);
        r.Key('V');
        Assert.Equal(("edit", "fly to the rock"), r.Events[^1]);
        r.Line.Stop();
    }

    [Fact]
    public void The_press_that_opened_the_line_does_not_close_it_but_the_next_one_does()
    {
        var r = new Rig();
        var before = Environment.TickCount - 50;
        r.Line.Start();
        var opened = Environment.TickCount;
        Assert.True(r.Key(PageUp, time: before)); // the opening press, handled after the line opened
        Assert.True(r.Key(PageUp, time: opened)); // stamped with the tick the line opened on (one open in three in game)
        Assert.True(r.Key(PageUp, lParam: Repeat)); // its auto-repeat
        Assert.Empty(r.Events);
        Assert.Same(r.Line, GameChatLine.Open);
        Assert.True(r.Key(PageUp, time: Environment.TickCount + 200));
        Assert.Equal(("cancel", ""), r.Events[^1]);
        Assert.Null(GameChatLine.Open);
    }

    [Fact]
    public void The_games_keyboard_reads_nothing_while_open_and_not_the_closing_key_till_it_is_released()
    {
        const string W = "W", Escape = "Escape", S = "S"; // DirectInput's pressed keys, as the game's list holds them
        static List<object> Frame(params object[] keys)
        {
            var l = new List<object>(keys);
            GameChatLine.FilterKeyboard(l);
            return l;
        }

        Frame(); // whatever an earlier test left
        Assert.Equal([W], Frame(W)); // closed: the game's keys as they are
        var r = new Rig();
        r.Line.Start();
        Assert.True(GameChatLine.FiltersKeyboard);
        Assert.Empty(Frame(W)); // held through the typing
        r.Key(Esc);
        Assert.Null(GameChatLine.Open);
        Assert.Empty(Frame(Escape, W)); // the Esc that cancelled is still down (it would open the game's menu), and W
        Assert.Equal([S], Frame(Escape, W, S)); // a fresh press counts
        Assert.Equal([S], Frame(W, S)); // Esc let go; W, held since before, stays hidden
        Assert.Equal([S], Frame(S)); // W let go
        Assert.False(GameChatLine.FiltersKeyboard);
        Assert.Equal([W, S], Frame(W, S)); // pressed again: the game's
    }

    [Fact]
    public void Losing_the_focus_closes_it_and_the_game_still_gets_the_message()
    {
        var r = new Rig();
        r.Line.Start();
        r.Type("x");
        Assert.False(r.Line.Message(GameChatLine.WmActivate, 1, 0, 0)); // activated: nothing happens
        Assert.Same(r.Line, GameChatLine.Open);
        Assert.False(r.Line.Message(GameChatLine.WmActivate, 0, 0, 0)); // Alt+Tabbed away
        Assert.Equal(("cancel", "x"), r.Events[^1]);
        Assert.Null(GameChatLine.Open);

        var r2 = new Rig();
        r2.Line.Start();
        Assert.False(r2.Line.Message(GameChatLine.WmKillFocus, 0, 0, 0));
        Assert.Equal("cancel", r2.Events[^1].Kind);
    }

    [Fact]
    public void Other_messages_and_alt_combos_are_the_games()
    {
        var r = new Rig();
        r.Line.Start();
        Assert.False(r.Line.Message(0x0200, 0, 0, 0)); // a mouse move
        Assert.False(r.Line.Message(0x0104, 0x73, 0, 0)); // Alt+F4 (WM_SYSKEYDOWN)
        Assert.Empty(r.Events);
        r.Line.Stop();
        Assert.Empty(r.Events); // Stop closes without an event
        Assert.Null(GameChatLine.Open);
    }

    [Fact]
    public void A_character_outside_the_BMP_arrives_whole()
    {
        var r = new Rig();
        r.Line.Start();
        const string rocket = "\U0001F680";
        Assert.True(r.Line.Message(GameChatLine.WmChar, rocket[0], 0, 0));
        Assert.Empty(r.Events); // no half character on the HUD
        Assert.True(r.Line.Message(GameChatLine.WmChar, rocket[1], 0, 0));
        Assert.Equal(("edit", rocket), r.Events[^1]);
        r.Line.Stop();
    }

    [Fact]
    public void A_second_line_replaces_the_first_and_without_the_hooks_none_opens()
    {
        var a = new Rig();
        var b = new Rig();
        a.Line.Start();
        b.Line.Start();
        Assert.Same(b.Line, GameChatLine.Open);
        Assert.False(a.Line.Message(GameChatLine.WmChar, 'x', 0, 0)); // the first one is closed
        b.Line.Stop();

        GameChatLine.Available = false;
        try
        {
            var c = new GameChatLine((_, _) => { }, null, _ => false);
            Assert.False(c.Start());
            Assert.Null(GameChatLine.Open);
        }
        finally
        {
            GameChatLine.Available = true;
        }
    }
}
