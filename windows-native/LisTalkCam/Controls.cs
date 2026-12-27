using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LisTalkCam;

/// <summary>Token brush lookup — custom-drawn controls resolve the same
/// ResourceDictionary keys as XAML (no hard-coded colours).</summary>
internal static class Tokens
{
    private static readonly Dictionary<string, IBrush> Cache = new();
    // FB-9 root cause (v2.2.3): this lookup used to be
    // Application.Current.Resources[key] — the ResourceDictionary INDEXER,
    // which does NOT traverse merged dictionaries in Avalonia 11.2. Since
    // the FB-2 fix moved the tokens into Tokens.axaml (merged via
    // ResourceInclude), every lookup missed, the fallback below was
    // cached, and ALL code-drawn controls (switches, meters, sparkline,
    // segmented controls, device-list art) rendered in the fallback
    // colour — switch ON and OFF mixed the same fallback with itself,
    // making the states literally identical (Gray's FB-9 report).
    // TryFindResource performs the real host lookup (merged dictionaries
    // included); the SmokeTest FB-9 stage guards this path.
    private static readonly Color Fallback = Color.Parse("#808080");
    public static IBrush B(string key)
    {
        if (Cache.TryGetValue(key, out var b)) return b;
        b = Application.Current is { } app && app.TryFindResource(key, out var v) && v is IBrush found
            ? found
            : new SolidColorBrush(Fallback);
        Cache[key] = b;
        return b;
    }
    public static Color C(string key) => B(key) is ISolidColorBrush s ? s.Color : Fallback;
    public static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (byte)(a.A + (b.A - a.A) * t), (byte)(a.R + (b.R - a.R) * t),
        (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
}

internal static class Sight
{
    /// <summary>Is it worth drawing? The app mostly runs in the tray or minimized, and Avalonia calls what is in a
    /// minimized window visible.</summary>
    public static bool IsSeen(this Visual v) => v.IsEffectivelyVisible && v.GetVisualRoot() is not Window { WindowState: WindowState.Minimized };
}

/// <summary>28-segment level meter (spec §3.6): segments light in the channel
/// colour up to 72%, warn to 90%, error above; 100 ms repaint from the owner.</summary>
public sealed class SegmentMeter : Control
{
    public static readonly StyledProperty<double> LevelProperty =
        AvaloniaProperty.Register<SegmentMeter, double>(nameof(Level));
    public static readonly StyledProperty<IBrush?> ChannelBrushProperty =
        AvaloniaProperty.Register<SegmentMeter, IBrush?>(nameof(ChannelBrush));

    static SegmentMeter() => AffectsRender<SegmentMeter>(LevelProperty, ChannelBrushProperty);

    public double Level { get => GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    public IBrush? ChannelBrush { get => GetValue(ChannelBrushProperty); set => SetValue(ChannelBrushProperty, value); }

    public override void Render(DrawingContext ctx)
    {
        const int n = 28;
        const double gap = 2.5;
        double w = Bounds.Width, h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        double segW = (w - gap * (n - 1)) / n;
        int lit = (int)Math.Round(Math.Clamp(Level, 0, 1) * n);
        var off = Tokens.B("SegOff");
        var warn = Tokens.B("Warn");
        var error = Tokens.B("Error");
        var channel = ChannelBrush ?? Tokens.B("Accent");
        for (int i = 0; i < n; i++)
        {
            IBrush fill = off;
            if (i < lit)
            {
                double r = (double)i / n;
                fill = r > 0.90 ? error : r > 0.72 ? warn : channel;
            }
            var rect = new Rect(i * (segW + gap), 0, segW, h);
            ctx.DrawRectangle(fill, null, new RoundedRect(rect, 2.5));
        }
    }
}

/// <summary>Cards side by side as long as each has the room it needs. A row is filled from edge to edge, and all in it
/// are equally high.</summary>
public sealed class CardPanel : Panel
{
    private const double Least = 400, Gap = 14;

    private List<List<Control>> Rows(double width)
    {
        int columns = double.IsInfinity(width) ? 1 : Math.Max(1, (int)((width + Gap) / (Least + Gap)));
        return Children.Where(c => c.IsVisible).Chunk(columns).Select(row => row.ToList()).ToList();
    }
    private static double Each(double width, List<Control> row) => (width - Gap * (row.Count - 1)) / row.Count;

    protected override Size MeasureOverride(Size available)
    {
        double height = 0;
        var rows = Rows(available.Width);
        foreach (var row in rows)
        {
            foreach (var c in row) c.Measure(new Size(Each(available.Width, row), double.PositiveInfinity));
            height += row.Max(c => c.DesiredSize.Height);
        }
        return new Size(double.IsInfinity(available.Width) ? 0 : available.Width, height + Gap * Math.Max(0, rows.Count - 1));
    }

    protected override Size ArrangeOverride(Size size)
    {
        double y = 0;
        foreach (var row in Rows(size.Width))
        {
            double width = Each(size.Width, row), height = row.Max(c => c.DesiredSize.Height), x = 0;
            foreach (var c in row) { c.Arrange(new Rect(x, y, width, height)); x += width + Gap; }
            y += height + Gap;
        }
        return size;
    }
}

/// <summary>Latency sparkline (spec §3.5): last-60 s polyline, accent stroke
/// 1.6 px with a 9% alpha fill underneath. Points are pushed by the owner.</summary>
public sealed class Sparkline : Control
{
    private IReadOnlyList<double> _points = Array.Empty<double>();
    public void SetPoints(IReadOnlyList<double> points) { _points = points; InvalidateVisual(); }

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w <= 0 || h <= 0 || _points.Count < 2) return;
        double maxv = Math.Max(50.0, _points.Max() * 1.2);
        var pts = new Point[_points.Count];
        for (int i = 0; i < _points.Count; i++)
        {
            double x = 2 + i * (w - 4) / 59.0;
            double y = h - 3 - (_points[i] / maxv) * (h - 6);
            pts[i] = new Point(x, Math.Clamp(y, 1, h - 1));
        }
        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(pts[0], false);
            for (int i = 1; i < pts.Length; i++) g.LineTo(pts[i]);
            g.EndFigure(false);
        }
        var fillGeo = new StreamGeometry();
        using (var g = fillGeo.Open())
        {
            g.BeginFigure(pts[0], true);
            for (int i = 1; i < pts.Length; i++) g.LineTo(pts[i]);
            g.LineTo(new Point(pts[^1].X, h));
            g.LineTo(new Point(pts[0].X, h));
            g.EndFigure(true);
        }
        var accent = Tokens.C("Accent");
        ctx.DrawGeometry(new SolidColorBrush(Color.FromArgb(23, accent.R, accent.G, accent.B)), null, fillGeo);
        ctx.DrawGeometry(null, new Pen(Tokens.B("Accent"), 1.6), line);
    }
}

/// <summary>Breathing status dot (spec §3.1/§3.2): expanding ring while active,
/// a static grey dot while inactive.</summary>
public sealed class PulseDot : Control
{
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<PulseDot, bool>(nameof(IsActive), true);
    public bool IsActive { get => GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }

    private DispatcherTimer? _timer;
    private double _phase;
    static PulseDot() => AffectsRender<PulseDot>(IsActiveProperty);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _timer.Tick += (_, _) => { _phase = (_phase + 0.045) % 1.0; if (IsActive && this.IsSeen()) InvalidateVisual(); };
        _timer.Start();
    }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer?.Stop(); _timer = null;
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext ctx)
    {
        double d = Math.Min(Bounds.Width, Bounds.Height);
        if (d <= 0) return;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        if (!IsActive)
        {
            ctx.DrawEllipse(Tokens.B("Text3"), null, center, d / 4, d / 4);
            return;
        }
        var accent = Tokens.C("Accent");
        double ringR = d / 4 + _phase * d / 4;
        byte alpha = (byte)(130 * (1 - _phase));
        ctx.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(alpha, accent.R, accent.G, accent.B)), 1.5),
            center, ringR, ringR);
        ctx.DrawEllipse(Tokens.B("Accent"), null, center, d / 4, d / 4);
    }
}

/// <summary>Scanning ring for the discovery radar bar (spec §3.9): a rotating
/// accent arc over a dim full ring.</summary>
public sealed class Spinner : Control
{
    private DispatcherTimer? _timer;
    private double _angle;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => { _angle = (_angle + 14) % 360; if (this.IsSeen()) InvalidateVisual(); };
        _timer.Start();
    }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer?.Stop(); _timer = null;
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext ctx)
    {
        double d = Math.Min(Bounds.Width, Bounds.Height);
        if (d <= 4) return;
        double r = d / 2 - 1.5;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        ctx.DrawEllipse(null, new Pen(Tokens.B("AccentDim"), 2), center, r, r);
        double a0 = _angle * Math.PI / 180.0, sweep = 270 * Math.PI / 180.0;
        var start = new Point(center.X + r * Math.Cos(a0), center.Y + r * Math.Sin(a0));
        var end = new Point(center.X + r * Math.Cos(a0 + sweep), center.Y + r * Math.Sin(a0 + sweep));
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(start, false);
            g.ArcTo(end, new Size(r, r), 0, true, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, new Pen(Tokens.B("Accent"), 2) { LineCap = PenLineCap.Round }, geo);
    }
}

public enum SwitchVariant { Accent, Sky }

/// <summary>Spec §3.8 switch: 42×24 (small 38×22), off = #2A3648 track /
/// #8B98AB knob, on = channel-dim track / channel knob, 150 ms slide.</summary>
public sealed class SwitchControl : Control
{
    public static readonly StyledProperty<bool> IsCheckedProperty =
        AvaloniaProperty.Register<SwitchControl, bool>(nameof(IsChecked));
    public static readonly StyledProperty<SwitchVariant> VariantProperty =
        AvaloniaProperty.Register<SwitchControl, SwitchVariant>(nameof(Variant));
    public static readonly StyledProperty<bool> SmallProperty =
        AvaloniaProperty.Register<SwitchControl, bool>(nameof(Small));
    private static readonly StyledProperty<double> AnimProgressProperty =
        AvaloniaProperty.Register<SwitchControl, double>("AnimProgress");

    public event EventHandler<bool>? CheckedChanged;

    public bool IsChecked { get => GetValue(IsCheckedProperty); set => SetValue(IsCheckedProperty, value); }
    public SwitchVariant Variant { get => GetValue(VariantProperty); set => SetValue(VariantProperty, value); }
    public bool Small { get => GetValue(SmallProperty); set => SetValue(SmallProperty, value); }

    public SwitchControl()
    {
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        Transitions = new Transitions { new DoubleTransition { Property = AnimProgressProperty, Duration = TimeSpan.FromMilliseconds(150) } };
    }

    static SwitchControl() => AffectsRender<SwitchControl>(IsCheckedProperty, VariantProperty, AnimProgressProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsCheckedProperty)
            SetValue(AnimProgressProperty, IsChecked ? 1.0 : 0.0);
    }

    public void Toggle()
    {
        IsChecked = !IsChecked;
        CheckedChanged?.Invoke(this, IsChecked);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (new Rect(Bounds.Size).Contains(e.GetPosition(this))) { Focus(); Toggle(); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Space or Key.Enter) { Toggle(); e.Handled = true; }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>To a screen reader a drawn switch is nothing at all. This says that it is one, whether
    /// it is on, and what it is for: the title in its row, in the language shown.</summary>
    private sealed class Peer(SwitchControl owner) : ControlAutomationPeer(owner), IToggleProvider
    {
        public ToggleState ToggleState => owner.IsChecked ? ToggleState.On : ToggleState.Off;
        public void Toggle() { if (owner.IsEffectivelyEnabled) owner.Toggle(); }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        protected override string? GetNameCore() => owner.GetVisualAncestors().Take(2)
            .SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>()).FirstOrDefault()?.Text;
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
    }

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        double p = GetValue(AnimProgressProperty);
        bool sky = Variant == SwitchVariant.Sky;
        // FB-9: ON must be unmistakable — the track fills with the FULL
        // accent colour (the old code filled it with the DIM variant, a
        // near-black green barely different from the OFF track) and the
        // knob goes white. OFF stays TrackOff + KnobOff. The two states
        // now differ in track colour, track brightness, knob colour and
        // knob position.
        var track = Tokens.Mix(Tokens.C("TrackOff"), Tokens.C(sky ? "Sky" : "Accent"), p);
        var knob = Tokens.Mix(Tokens.C("KnobOff"), Colors.White, p);
        ctx.DrawRectangle(new SolidColorBrush(track), null, new RoundedRect(new Rect(0, 0, w, h), h / 2));
        double d = h - 6;
        double x = 3 + p * (w - d - 6);
        ctx.DrawEllipse(new SolidColorBrush(knob), null, new Point(x + d / 2, h / 2), d / 2, d / 2);
        if (IsFocused)
            ctx.DrawRectangle(null, new Pen(Tokens.B("StrokeHi"), 1), new RoundedRect(new Rect(0.5, 0.5, w - 1, h - 1), h / 2));
    }
}

/// <summary>Segmented control (spec §3.10): SurfaceIn tray, selected item
/// SurfaceHi + semibold. Selection is code-managed (no engine binding inside).</summary>
public sealed class SegmentedControl : Border
{
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly List<Button> _buttons = new();
    public event EventHandler<int>? SelectionChanged;
    public int SelectedIndex { get; private set; } = -1;

    public SegmentedControl()
    {
        Background = Tokens.B("SurfaceIn");
        BorderBrush = Tokens.B("Stroke");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(10);
        Padding = new Thickness(3);
        Child = _row;
    }

    public void SetItems(IReadOnlyList<string> items, int selected)
    {
        _buttons.Clear();
        _row.Children.Clear();
        for (int i = 0; i < items.Count; i++)
        {
            int idx = i;
            var b = new Button
            {
                Content = items[i],
                FontSize = 12,
                Padding = new Thickness(13, 6),
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(0),
            };
            b.Click += (_, _) => Select(idx, raise: true);
            _buttons.Add(b);
            _row.Children.Add(b);
        }
        Select(selected, raise: false);
    }

    public void Select(int idx, bool raise)
    {
        if (idx < 0 || idx >= _buttons.Count) return;
        SelectedIndex = idx;
        for (int i = 0; i < _buttons.Count; i++)
        {
            bool on = i == idx;
            _buttons[i].Background = on ? Tokens.B("SurfaceHi") : Brushes.Transparent;
            _buttons[i].Foreground = on ? Tokens.B("Text1") : Tokens.B("Text2");
            _buttons[i].FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
        }
        if (raise) SelectionChanged?.Invoke(this, idx);
    }
}

/// <summary>Theme colour (Settings): follow Windows, a ready-made colour, or any other.</summary>
public sealed class AccentPicker : StackPanel
{
    /// <summary>The new setting; false while the mouse is still dragging.</summary>
    public event Action<string, bool>? Picked;

    private readonly List<(string? Value, Button Button)> _choices = new();
    private readonly Avalonia.Controls.Shapes.Ellipse _systemDot = Dot(14), _ownDot = Dot(14);
    private readonly TextBlock _systemText = new() { FontSize = 12 }, _ownText = new() { FontSize = 12 };
    private readonly HueBar _bar = new() { Width = 260, Height = 24 };
    private readonly TextBox _hex = new() { Classes = { "mono-input" }, Width = 104, MaxLength = 7, Watermark = "#RRGGBB", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _hint = new() { FontSize = 11.5, Foreground = Tokens.B("Text2"), TextWrapping = TextWrapping.Wrap, MaxWidth = 260 };
    private string _value = "";

    public AccentPicker()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 6;
        Add("system", Labelled(_systemDot, _systemText));
        foreach (var hex in Skin.Presets)
        {
            var dot = Dot(18);
            dot.Fill = new SolidColorBrush(Color.Parse(hex));
            Add(hex == Skin.Green ? "" : hex, dot);
        }
        Add(null, Labelled(_ownDot, _ownText)).Flyout = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            Content = new StackPanel { Margin = new Thickness(9), Spacing = 10, Children = { _bar, _hex, _hint } },
        };
        _bar.Changed += (c, done) =>
        {
            string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            Pick(hex, done);
            _hex.Text = hex;
        };
        _hex.TextChanged += (_, _) =>
        {
            if (!_hex.IsKeyboardFocusWithin) return; // written by Show or the bar, and reported late
            string hex = "#" + (_hex.Text ?? "").Trim().TrimStart('#').ToUpperInvariant();
            if (hex.Length == 7 && Color.TryParse(hex, out _)) Pick(hex, true);
        };
    }

    /// <summary>Show this setting, in the current language and colours.</summary>
    public void Show(string value)
    {
        _value = value;
        _systemText.Text = Loc.Tr("跟随系统");
        _ownText.Text = Loc.T("自定义", "Custom");
        _hint.Text = Loc.T("拖动选颜色，或直接填色号。为了看得清，明暗会按深浅色自动调整。",
            "Drag to pick a colour, or type its code. LisTalkCam makes it lighter or darker where needed so that text stays readable.");
        _systemDot.Fill = new SolidColorBrush(Skin.SystemAccent);
        bool own = value.StartsWith('#') && !Skin.Presets.Contains(value);
        _ownDot.Fill = own && Color.TryParse(value, out var c) ? new SolidColorBrush(c) : HueBar.Rainbow;
        if (own && !_hex.IsKeyboardFocusWithin && !_bar.IsFocused) { _hex.Text = value; _bar.Hue = Color.Parse(value).ToHsv().H; }
        foreach (var (v, button) in _choices)
            button.BorderBrush = (v is null ? own : v == value) ? Tokens.B("Text1") : v is null or "system" ? Tokens.B("Stroke") : Brushes.Transparent;
    }

    private void Pick(string value, bool done) { Show(value); Picked?.Invoke(value, done); }

    private Button Add(string? value, Control content)
    {
        var b = new Button
        {
            Content = content, Height = 28, MinWidth = 28, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(2),
            Padding = new Thickness(value is null or "system" ? 9 : 3, 0), Background = Brushes.Transparent, Foreground = Tokens.B("Text1"),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (value is not null) b.Click += (_, _) => Pick(value, true);
        _choices.Add((value, b));
        Children.Add(b);
        return b;
    }

    private static Avalonia.Controls.Shapes.Ellipse Dot(double size) => new() { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
    private static StackPanel Labelled(Control dot, TextBlock text)
    {
        text.VerticalAlignment = VerticalAlignment.Center;
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, text } };
    }
}

/// <summary>All hues in a row; drag, or use the arrow keys, to choose one.</summary>
public sealed class HueBar : Control
{
    public event Action<Color, bool>? Changed;
    private double _hue = 160;
    public double Hue { set { _hue = value; InvalidateVisual(); } }

    private static Color At(double hue) => new HsvColor(1, hue % 360, .72, 1).ToRgb();
    public static IBrush Rainbow { get; } = MakeRainbow();
    private static IBrush MakeRainbow()
    {
        var stops = new GradientStops();
        for (int i = 0; i <= 12; i++) stops.Add(new GradientStop(At(i * 30), i / 12.0));
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, .5, RelativeUnit.Relative), EndPoint = new RelativePoint(1, .5, RelativeUnit.Relative),
            GradientStops = stops,
        };
    }

    public HueBar() { Focusable = true; Cursor = new Cursor(StandardCursorType.Hand); }

    private void Choose(double hue, bool done)
    {
        _hue = Math.Clamp(hue, 0, 359.9);
        InvalidateVisual();
        Changed?.Invoke(At(_hue), done);
    }
    private double HueAt(PointerEventArgs e) => (e.GetPosition(this).X - Bounds.Height / 2) / Math.Max(1, Bounds.Width - Bounds.Height) * 360;

    protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); Focus(); e.Pointer.Capture(this); Choose(HueAt(e), false); }
    protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); if (e.Pointer.Captured == this) Choose(HueAt(e), false); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); e.Pointer.Capture(null); Choose(HueAt(e), true); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Left or Key.Right)) return;
        Choose(_hue + (e.Key == Key.Left ? -5 : 5), true);
        e.Handled = true;
    }

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        ctx.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size)); // the whole height takes the mouse
        ctx.DrawRectangle(Rainbow, null, new RoundedRect(new Rect(h / 2 - 5, h / 2 - 5, w - h + 10, 10), 5));
        ctx.DrawEllipse(new SolidColorBrush(At(_hue)), new Pen(Tokens.B("Text1"), 2.5),
            new Point(h / 2 + _hue / 360 * (w - h), h / 2), h / 2 - 2, h / 2 - 2);
    }
}
