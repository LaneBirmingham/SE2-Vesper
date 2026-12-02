using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SE2Vesper.Hud;
using Path = Avalonia.Controls.Shapes.Path;
using HarmonyLib;
using Keen.Game2.Client.UI.InGame;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.UI.EngineComponents;
using Keen.VRage.UI.Screens;

namespace SE2Vesper.Game;

/// <summary>
/// Vesper's face in game: a HUD screen on the game's own HUD layer (<see cref="ScreenLayer.Bottom"/>, like the hit
/// marker), so the game hides it for the escape menu, dialogs and the HUD toggle. It never takes input or focus.
/// Created when a world's in-game UI loads, disposed before it unloads. The state comes from the companion through
/// <see cref="HudHost"/>; the view model's per-frame <c>Update</c> (UI thread) reads it and updates the controls.
/// </summary>
internal static class VesperHud
{
    private static HudHost? _host;
    private static LinkLog? _log;
    private static ScreenHandle? _handle;

    internal static HudHost Host => _host!;
    internal static void Log(string m) => _log?.Error(m);

    /// <summary>Connects the hooks (patched by the "Vesper HUD" feature) to the link's HUD state.</summary>
    internal static void Attach(HudHost host, LinkLog log)
    {
        if (!Hooks.Hud.On)
            return;
        _host = host;
        _log = log;
        // Never touch Avalonia here: an early Dispatcher.UIThread can bind Avalonia to the wrong thread (the game
        // hangs while loading). The screen opens from the world-loaded hook, on the UI thread.
        host.ReportRender("hooked, waiting for a world");
    }

    private static void AfterLoaded()
    {
        if (_host is not null)
            Dispatcher.UIThread.Post(Open);
    }

    private static void BeforeUnload()
    {
        try
        {
            _handle?.Dispose();
        }
        catch (Exception e)
        {
            _log?.Error($"hud: dispose failed: {e.Message}");
        }
        _handle = null;
        _host?.ReportRender("closed (world unloaded)");
    }

    private static void Open()
    {
        try
        {
            _handle?.Dispose();
            var sm = EngineComponent.Get<UIEngineComponent>().ScreenManager;
            var view = sm.CreateAdvancedScreen(typeof(VesperHudScreen), new VesperHudViewModel(), ScreenLayer.Bottom);
            _handle = sm.CreateScreenHandle(view);
            view.Open(false, true);
            _host?.ReportRender("open");
            _log?.Info("hud: screen open");
        }
        catch (Exception e)
        {
            _host?.ReportRender($"off: {e.GetType().Name}: {e.Message}");
            _log?.Error($"hud: could not open the screen: {e}");
        }
    }
}

public sealed class VesperHudViewModel : ScreenViewModel
{
    internal VesperHudScreen? View;
    private int _failures;

    public VesperHudViewModel() : base(null)
    {
        NeedsGeneralUIInput = false; // never turns on the UI cursor
        AllowsInputBelowUI = true; // never blocks gameplay input
        CanHaveFocus = false;
        AssignNoTransition();
    }

    protected override void Update()
    {
        base.Update();
        SE2Vesper.Link.PerfMeter.Shared.Beat("frame"); // the game's frame pace, for vesper perf
        if (View is null || _failures > 30)
            return;
        try
        {
            using (SE2Vesper.Link.PerfMeter.Shared.Time("hud.frame"))
                View.Refresh(VesperHud.Host.Current(DateTime.UtcNow));
            _failures = 0;
        }
        catch (Exception e)
        {
            if (++_failures == 1)
                VesperHud.Log($"hud: frame failed: {e}");
            if (_failures > 30)
                VesperHud.Host.ReportRender($"off: {e.GetType().Name}: {e.Message}");
        }
    }
}

/// <summary>The panel: an animated holo core (Vesper), her state, the last exchange, and the job list.</summary>
public sealed class VesperHudScreen : ScreenView
{
    private static readonly Color Cyan = Color.Parse("#FF5FD4F4");
    private static readonly Color Text = Color.Parse("#FFC9E4EA");
    private static readonly Color Dim = Color.Parse("#FF7F9BA3");
    private static readonly Color Amber = Color.Parse("#FFE08A0D");
    private static readonly Color Green = Color.Parse("#FF2EA25A");
    private static readonly Color Red = Color.Parse("#FFD0222A");
    private static readonly Color Violet = Color.Parse("#FFB48CFF");
    private static readonly FontFamily Mono = new("RobotoMono");

    private readonly Border _panel;
    private readonly StackPanel _body;
    private readonly TextBlock _name, _stateIcon, _state, _heard, _reply, _note, _hint, _badge;
    private readonly StackPanel _jobs;
    private readonly Border _full;
    private readonly StackPanel _fullLines;
    private readonly TextBlock _fullStateIcon, _fullState, _fullHint;
    private readonly Canvas _avatar;
    private readonly RotateTransform _ringA = new(), _ringB = new(), _ringC = new();
    private readonly ScaleTransform _coreScale = new();
    private readonly Ellipse _core, _halo;
    private readonly Rectangle[] _bars = new Rectangle[7];
    // The bars move by render transform only: changing Height would re-run layout (and text wrapping) every frame.
    private readonly ScaleTransform[] _barScale = new ScaleTransform[7];
    private const double BarHeight = 18;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private HudModel? _last;
    private double _level, _phase;

    private static SolidColorBrush B(Color c, double a = 1) => new(c, a);

    private static TextBlock T(double size, Color c, bool wrap = false, bool mono = false) => new()
    {
        FontSize = size,
        Foreground = B(c),
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
        FontFamily = mono ? Mono : FontFamily.Default,
        IsHitTestVisible = false,
    };

    private static Path Arc(double r, double startDeg, double sweepDeg, Color c, double width, RotateTransform rot)
    {
        double a0 = startDeg * System.Math.PI / 180, a1 = (startDeg + sweepDeg) * System.Math.PI / 180;
        var p0 = new Point(40 + r * System.Math.Cos(a0), 40 + r * System.Math.Sin(a0));
        var p1 = new Point(40 + r * System.Math.Cos(a1), 40 + r * System.Math.Sin(a1));
        var fig = new PathFigure { StartPoint = p0, IsClosed = false, IsFilled = false };
        fig.Segments!.Add(new ArcSegment { Point = p1, Size = new Size(r, r), SweepDirection = SweepDirection.Clockwise, IsLargeArc = sweepDeg > 180 });
        var g = new PathGeometry();
        g.Figures!.Add(fig);
        return new Path
        {
            Data = g, Stroke = B(c), StrokeThickness = width, Width = 80, Height = 80,
            RenderTransform = rot, RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            StrokeLineCap = PenLineCap.Round, IsHitTestVisible = false,
        };
    }

    public VesperHudScreen()
    {
        SkipResourcePinning = true;
        IsHitTestVisible = false;
        Focusable = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        _avatar = new Canvas { Width = 80, Height = 80, IsHitTestVisible = false };
        _halo = new Ellipse { Width = 40, Height = 40, Fill = B(Cyan, 0.08), Stroke = B(Cyan, 0.30), StrokeThickness = 1 };
        Canvas.SetLeft(_halo, 20);
        Canvas.SetTop(_halo, 20);
        _core = new Ellipse
        {
            Width = 16, Height = 16, Fill = B(Cyan, 0.9),
            RenderTransform = _coreScale, RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        };
        Canvas.SetLeft(_core, 32);
        Canvas.SetTop(_core, 32);
        _avatar.Children.Add(_halo);
        _avatar.Children.Add(Arc(37, 0, 110, Cyan, 2, _ringA));
        _avatar.Children.Add(Arc(37, 180, 70, Cyan, 2, _ringA));
        _avatar.Children.Add(Arc(31, 60, 150, Violet, 1.5, _ringB));
        _avatar.Children.Add(Arc(31, 260, 40, Violet, 1.5, _ringB));
        _avatar.Children.Add(Arc(25, 20, 60, Cyan, 3, _ringC));
        _avatar.Children.Add(Arc(25, 200, 60, Cyan, 3, _ringC));
        _avatar.Children.Add(_core);

        var bars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Height = 18, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < _bars.Length; i++)
        {
            _barScale[i] = new ScaleTransform(1, 3 / BarHeight);
            _bars[i] = new Rectangle
            {
                Width = 4, Height = BarHeight, Fill = B(Cyan, 0.9), VerticalAlignment = VerticalAlignment.Center, RadiusX = 1, RadiusY = 1,
                RenderTransform = _barScale[i], RenderTransformOrigin = RelativePoint.Center,
            };
            bars.Children.Add(_bars[i]);
        }

        _name = T(20, Cyan);
        _name.Text = "VESPER";
        _name.FontWeight = FontWeight.SemiBold;
        _name.LetterSpacing = 3;
        (_stateIcon, _state, var stateRow) = StateLabel();
        _badge = T(13, Amber, mono: true);
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _name, bars } };
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children =
            {
                _avatar,
                new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Children = { titleRow, stateRow, _badge } },
            },
        };

        _heard = T(14, Dim, wrap: true);
        _heard.FontStyle = FontStyle.Italic;
        _heard.MaxHeight = 40;
        _reply = T(16, Text, wrap: true);
        _reply.MaxHeight = 170;
        _note = T(12, Amber, mono: true);
        _jobs = new StackPanel { Spacing = 4 };
        _hint = T(11, Dim, wrap: true, mono: true); // long key names wrap instead of losing the last keys
        _hint.HorizontalAlignment = HorizontalAlignment.Right;
        _hint.TextAlignment = TextAlignment.Right;

        _body = new StackPanel { Spacing = 6, Children = { _heard, _reply, _note, _jobs, _hint } };
        _panel = new Border
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(28, 0, 0, 80),
            Width = 420,
            Padding = new Thickness(12, 10, 14, 10),
            Background = B(Color.Parse("#FF001C2A"), 0.72),
            BorderBrush = B(Cyan, 0.45),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = new StackPanel { Spacing = 8, Children = { header, _body } },
            IsVisible = false,
        };

        // The full-text panel: the conversation so far over the middle of the screen, newest at the bottom; what
        // does not fit drops off the top (nothing scrolls: the HUD never takes input).
        var fullTitle = T(18, Cyan);
        fullTitle.Text = "VESPER";
        fullTitle.FontWeight = FontWeight.SemiBold;
        fullTitle.LetterSpacing = 3;
        (_fullStateIcon, _fullState, var fullStateRow) = StateLabel();
        fullStateRow.VerticalAlignment = VerticalAlignment.Center;
        _fullHint = T(12, Dim, mono: true);
        _fullHint.VerticalAlignment = VerticalAlignment.Center;
        var fullHeader = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 10) };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children = { fullTitle, fullStateRow } };
        DockPanel.SetDock(left, Dock.Left);
        DockPanel.SetDock(_fullHint, Dock.Right);
        fullHeader.Children.Add(left);
        fullHeader.Children.Add(_fullHint);
        _fullLines = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Bottom };
        var clip = new NewestAtBottom { ClipToBounds = true, Children = { _fullLines } };
        var fullBody = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(fullHeader, Dock.Top);
        fullBody.Children.Add(fullHeader);
        fullBody.Children.Add(clip);
        _full = new Border
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(40, 70, 40, 215), // clear of the game's control hints over the hotbar
            MaxWidth = 1100,
            Padding = new Thickness(22, 16, 22, 18),
            Background = B(Color.Parse("#FF001C2A"), 0.88),
            BorderBrush = B(Cyan, 0.5),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = fullBody,
            IsVisible = false,
        };
        Content = new Panel { IsHitTestVisible = false, Children = { _panel, _full } };
        if (DataContext is VesperHudViewModel vm)
            vm.View = this;
    }

    // The game's RobotoMono has no geometric shapes or block elements (●, ◌, ◆, ▌ draw as nothing) and its NotoSans
    // italic face has none either (a box); NotoSans regular has them all. So a state's icon is its own text in the
    // default font beside the mono word, and the typed line is drawn upright.
    private static (string Icon, string Word, Color Color) StateOf(string mode) => mode switch
    {
        "listening" => ("●", "LISTENING", Red),
        "transcribing" => ("◌", "HEARING YOU", Amber),
        "typing" => ("▌", "TYPING", Amber),
        "thinking" => ("◌", "THINKING", Violet),
        "speaking" => ("◆", "SPEAKING", Cyan),
        _ => ("", "ONLINE", Dim),
    };

    private static (TextBlock Icon, TextBlock Word, StackPanel Row) StateLabel()
    {
        var icon = T(13, Dim);
        var word = T(13, Dim, mono: true);
        icon.VerticalAlignment = VerticalAlignment.Center;
        word.VerticalAlignment = VerticalAlignment.Center;
        return (icon, word, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { icon, word } });
    }

    private static void ShowState(TextBlock icon, TextBlock word, string mode)
    {
        var (i, w, c) = StateOf(mode);
        icon.Text = i;
        icon.IsVisible = i.Length > 0;
        icon.Foreground = B(c);
        word.Text = w;
        word.Foreground = B(c);
    }

    /// <summary>The caret the companion puts after the line being typed (HudState's heard while typing).</summary>
    private const char TypingCaret = '▌';

    private static string Elapsed(double s) => s < 60 ? $"{s:0}s" : $"{(int)(s / 60)}m{(int)(s % 60):00}s";

    private void RebuildFull(HudModel m)
    {
        ShowState(_fullStateIcon, _fullState, m.Mode);
        _fullHint.Text = m.Hint;
        _fullLines.Children.Clear();
        if (m.Transcript.Count == 0)
        {
            var empty = T(15, Dim, wrap: true);
            empty.Text = "Nothing said yet.";
            _fullLines.Children.Add(empty);
        }
        foreach (var l in m.Transcript)
        {
            var (who, color) = l.Who switch
            {
                "you" => ("YOU", Dim),
                "job" => ("JOB", Amber),
                _ => ("VESPER", Cyan),
            };
            var label = T(11, color, mono: true);
            label.Text = who;
            label.LetterSpacing = 2;
            var text = T(17, l.Who == "you" ? Dim : Text, wrap: true);
            text.Text = l.Text;
            if (l.Who == "you")
                text.FontStyle = FontStyle.Italic;
            _fullLines.Children.Add(new StackPanel { Spacing = 2, Children = { label, text } });
        }
    }

    private void Rebuild(HudModel m)
    {
        _full.IsVisible = m.Full;
        _panel.IsVisible = !m.Full;
        if (m.Full)
        {
            RebuildFull(m);
            return;
        }
        ShowState(_stateIcon, _state, m.Mode);
        int running = m.Jobs.Count(j => j.State is "running" or "queued");
        _badge.Text = running == 0 ? "" : running == 1 ? "1 JOB RUNNING" : $"{running} JOBS RUNNING";
        _badge.IsVisible = running > 0;
        _heard.Text = m.Heard.Length == 0 ? "" : $"“{m.Heard}”";
        _heard.FontStyle = m.Heard.EndsWith(TypingCaret) ? FontStyle.Normal : FontStyle.Italic;
        _heard.IsVisible = m.Expanded && m.Heard.Length > 0;
        _reply.Text = m.Reply;
        _reply.IsVisible = m.Expanded && m.Reply.Length > 0;
        _note.Text = m.Note;
        _note.IsVisible = m.Expanded && m.Note.Length > 0;
        _hint.Text = m.Hint;
        _hint.IsVisible = m.Expanded && m.Hint.Length > 0;
        _jobs.Children.Clear();
        foreach (var j in m.Jobs)
        {
            bool done = j.State == "done", failed = j.State is "failed" or "cancelled";
            var dot = done ? Green : failed ? Red : Amber;
            var title = T(13, done ? Dim : Text, mono: true);
            title.Text = $"JOB #{j.Id}  {j.Label}";
            var meta = T(12, dot, mono: true);
            meta.Text = (done ? "done" : failed ? j.State : j.Activity) + $"  ·  {Elapsed(j.Elapsed)}";
            // A stripe and the text side by side (this renderer fills a Border with uneven thickness).
            var stripe = new Rectangle { Width = 3, Fill = B(dot, 0.95), VerticalAlignment = VerticalAlignment.Stretch };
            var text = new StackPanel { Spacing = 0, Margin = new Thickness(8, 1, 0, 1), Children = { title, meta } };
            var row = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(stripe, Dock.Left);
            row.Children.Add(stripe);
            row.Children.Add(text);
            _jobs.Children.Add(row);
        }
        _jobs.IsVisible = m.Jobs.Count > 0 && (m.Expanded || running > 0);
        _panel.Width = m.Expanded ? 420 : 300;
        _panel.Opacity = m.Expanded ? 1.0 : 0.7;
        _body.IsVisible = m.Expanded || running > 0;
    }

    internal void Refresh(HudModel m)
    {
        if (!m.Visible)
        {
            if (_panel.IsVisible)
                _panel.IsVisible = false;
            if (_full.IsVisible)
                _full.IsVisible = false;
            _last = m;
            return;
        }
        if (!ReferenceEquals(m, _last))
        {
            if (_last is null || !_last.Visible || !m.SameAs(_last))
                Rebuild(m);
            _last = m;
        }
        if (!m.Full)
            Animate(m);
    }

    private void Animate(HudModel m)
    {
        double t = _clock.Elapsed.TotalSeconds;
        double speed = m.Mode switch { "thinking" => 4.0, "listening" => 1.6, "speaking" => 2.2, "transcribing" => 3.0, _ => 0.6 };
        _phase += speed / 60.0;
        _ringA.Angle = _phase * 40 % 360;
        _ringB.Angle = -_phase * 65 % 360;
        _ringC.Angle = _phase * 110 % 360;
        double target = m.Mode switch
        {
            "listening" => m.Level,
            "speaking" => 0.35 + 0.35 * System.Math.Abs(System.Math.Sin(t * 9.0)) * System.Math.Abs(System.Math.Sin(t * 3.7)),
            "thinking" => 0.2 + 0.15 * System.Math.Sin(t * 6),
            _ => 0.05 + 0.04 * System.Math.Sin(t * 1.5),
        };
        _level += (target - _level) * 0.25;
        double s = 0.8 + _level * 0.9;
        _coreScale.ScaleX = s;
        _coreScale.ScaleY = s;
        var coreColor = m.Mode switch { "listening" => Red, "thinking" => Violet, "transcribing" => Amber, _ => Cyan };
        if (_core.Fill is SolidColorBrush cb && cb.Color != coreColor)
            _core.Fill = B(coreColor, 0.85);
        for (int i = 0; i < _bars.Length; i++)
        {
            double wobble = 0.5 + 0.5 * System.Math.Sin(t * (7 + i * 1.3) + i);
            _barScale[i].ScaleY = (3 + 15 * _level * wobble) / BarHeight;
        }
    }
}

/// <summary>
/// The full text's body: its child keeps its own height and sits on the bottom edge, so when the conversation is
/// taller than the screen the newest lines show and the oldest are clipped off the top. (A bottom-aligned child in a
/// plain Panel is squeezed to the panel's height and laid out from the top, which clipped the newest lines.)
/// </summary>
internal sealed class NewestAtBottom : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        double w = 0, h = 0;
        foreach (var c in Children)
        {
            c.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            w = System.Math.Max(w, c.DesiredSize.Width);
            h = System.Math.Max(h, c.DesiredSize.Height);
        }
        return new Size(System.Math.Min(w, availableSize.Width), System.Math.Min(h, availableSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var c in Children)
            c.Arrange(new Rect(0, finalSize.Height - c.DesiredSize.Height, finalSize.Width, c.DesiredSize.Height));
        return finalSize;
    }
}
