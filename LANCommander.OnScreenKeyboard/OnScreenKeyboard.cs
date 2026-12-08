using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace LANCommander.OnScreenKeyboard;

/// <summary>
/// Draws a <see cref="KeyboardEngine"/>'s keyboard as the physical one looks: staggered rows, wide
/// modifiers, the two-row Enter, a symbol key's shifted character above its own and its AltGr one in
/// the corner. Shows the cursor, or each hand's highlight in the dual-stick mode. Keys can be clicked
/// or tapped; a controller drives the engine directly.
/// </summary>
public class OnScreenKeyboard : Control
{
    public static readonly StyledProperty<KeyboardEngine?> EngineProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, KeyboardEngine?>(nameof(Engine));

    /// <summary>The largest a letter key gets, in pixels; it shrinks to fit narrower space.</summary>
    public static readonly StyledProperty<double> MaxKeySizeProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, double>(nameof(MaxKeySize), 88);

    public static readonly StyledProperty<double> KeyGapProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, double>(nameof(KeyGap), 8);

    /// <summary>Whether to show where the controller is: off while focus is elsewhere on the page.</summary>
    public static readonly StyledProperty<bool> ShowSelectionProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, bool>(nameof(ShowSelection), true);

    public static readonly StyledProperty<IBrush?> KeyBrushProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, IBrush?>(nameof(KeyBrush), new SolidColorBrush(Color.Parse("#2A2A2A")));

    public static readonly StyledProperty<IBrush?> ModifierKeyBrushProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, IBrush?>(nameof(ModifierKeyBrush), new SolidColorBrush(Color.Parse("#1E1E1E")));

    public static readonly StyledProperty<IBrush?> KeyBorderBrushProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, IBrush?>(nameof(KeyBorderBrush), new SolidColorBrush(Color.Parse("#1FFFFFFF")));

    public static readonly StyledProperty<IBrush?> HighlightKeyBrushProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, IBrush?>(nameof(HighlightKeyBrush), new SolidColorBrush(Color.Parse("#3D3D3D")));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, IBrush?>(nameof(Foreground), new SolidColorBrush(Color.Parse("#F0F0F0")));

    public static readonly StyledProperty<IBrush?> SecondaryForegroundProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, IBrush?>(nameof(SecondaryForeground), new SolidColorBrush(Color.Parse("#8C8C8C")));

    /// <summary>The cursor's ring, a modifier that's on, AltGr's legends.</summary>
    public static readonly StyledProperty<Color> AccentColorProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, Color>(nameof(AccentColor), Color.Parse("#4096FF"));

    /// <summary>The right hand's highlight in the dual-stick mode; the left's is the accent.</summary>
    public static readonly StyledProperty<Color> RightHandColorProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, Color>(nameof(RightHandColor), Color.Parse("#FA8C16"));

    /// <summary>What the triggers are called on the controller in hand: LT, L2, ZL.</summary>
    public static readonly StyledProperty<string> LeftTriggerLabelProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, string>(nameof(LeftTriggerLabel), "LT");

    public static readonly StyledProperty<string> RightTriggerLabelProperty =
        AvaloniaProperty.Register<OnScreenKeyboard, string>(nameof(RightTriggerLabel), "RT");

    static OnScreenKeyboard()
    {
        AffectsMeasure<OnScreenKeyboard>(EngineProperty, MaxKeySizeProperty, KeyGapProperty);
        AffectsRender<OnScreenKeyboard>(ShowSelectionProperty, KeyBrushProperty, ModifierKeyBrushProperty, KeyBorderBrushProperty,
            HighlightKeyBrushProperty, ForegroundProperty, SecondaryForegroundProperty, AccentColorProperty, RightHandColorProperty,
            LeftTriggerLabelProperty, RightTriggerLabelProperty);
    }

    public KeyboardEngine? Engine { get => GetValue(EngineProperty); set => SetValue(EngineProperty, value); }
    public double MaxKeySize { get => GetValue(MaxKeySizeProperty); set => SetValue(MaxKeySizeProperty, value); }
    public double KeyGap { get => GetValue(KeyGapProperty); set => SetValue(KeyGapProperty, value); }
    public bool ShowSelection { get => GetValue(ShowSelectionProperty); set => SetValue(ShowSelectionProperty, value); }
    public IBrush? KeyBrush { get => GetValue(KeyBrushProperty); set => SetValue(KeyBrushProperty, value); }
    public IBrush? ModifierKeyBrush { get => GetValue(ModifierKeyBrushProperty); set => SetValue(ModifierKeyBrushProperty, value); }
    public IBrush? KeyBorderBrush { get => GetValue(KeyBorderBrushProperty); set => SetValue(KeyBorderBrushProperty, value); }
    public IBrush? HighlightKeyBrush { get => GetValue(HighlightKeyBrushProperty); set => SetValue(HighlightKeyBrushProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public IBrush? SecondaryForeground { get => GetValue(SecondaryForegroundProperty); set => SetValue(SecondaryForegroundProperty, value); }
    public Color AccentColor { get => GetValue(AccentColorProperty); set => SetValue(AccentColorProperty, value); }
    public Color RightHandColor { get => GetValue(RightHandColorProperty); set => SetValue(RightHandColorProperty, value); }
    public string LeftTriggerLabel { get => GetValue(LeftTriggerLabelProperty); set => SetValue(LeftTriggerLabelProperty, value); }
    public string RightTriggerLabel { get => GetValue(RightTriggerLabelProperty); set => SetValue(RightTriggerLabelProperty, value); }

    // Keys typed in the last moment flash, fading out
    private static readonly TimeSpan FlashLength = TimeSpan.FromMilliseconds(180);
    private readonly Dictionary<int, DateTime> _flashes = new();
    private DispatcherTimer? _flashTimer;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property != EngineProperty)
            return;

        if (change.OldValue is KeyboardEngine old)
        {
            old.Changed -= OnEngineChanged;
            old.Feedback -= OnEngineFeedback;
        }

        if (change.NewValue is KeyboardEngine engine)
        {
            engine.Changed += OnEngineChanged;
            engine.Feedback += OnEngineFeedback;
        }
    }

    private void OnEngineChanged(object? sender, EventArgs e)
    {
        InvalidateMeasure();
        InvalidateVisual();

        // A resting motion pointer dims over a moment
        if (Engine?.Pointers.Count > 0)
            Tick();
    }

    private void OnEngineFeedback(object? sender, KeyboardFeedbackEventArgs e)
    {
        if (e.Feedback != KeyboardFeedback.Typed || e.Key == null)
            return;

        _flashes[e.Key.Index] = DateTime.UtcNow;
        Tick();
    }

    /// <summary>Redraws each frame while something's animating: a key's flash, a pointer dimming.</summary>
    private void Tick()
    {
        _flashTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            var now = DateTime.UtcNow;

            foreach (var index in _flashes.Where(f => now - f.Value > FlashLength).Select(f => f.Key).ToList())
                _flashes.Remove(index);

            var dimming = Engine?.Pointers.Any(p => now - p.LastMoved < PointerRest + PointerDim) == true;

            if (_flashes.Count == 0 && !dimming)
                _flashTimer?.Stop();

            InvalidateVisual();
        });

        if (!_flashTimer.IsEnabled)
            _flashTimer.Start();
    }

    // The motion pointer stays bright for a moment after it stops, then dims to show it's resting
    private static readonly TimeSpan PointerRest = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan PointerDim = TimeSpan.FromMilliseconds(800);
    private const double RestingOpacity = 0.4;

    /// <summary>
    /// A pointer: a round cursor on exactly where the controller's aimed or the finger is, coloured
    /// for the hand whose key it's choosing, so it's clear which key a press goes to.
    /// </summary>
    private void DrawPointer(DrawingContext context, KeyboardPointer pointer, double pitch, DateTime now)
    {
        var opacity = 1.0;

        if (pointer.DimsAtRest)
        {
            var resting = (now - pointer.LastMoved - PointerRest).TotalMilliseconds / PointerDim.TotalMilliseconds;
            opacity = resting <= 0 ? 1 : Math.Max(RestingOpacity, 1 - resting * (1 - RestingOpacity));
        }

        var color = pointer.Hand == KeyHand.Right ? RightHandColor : AccentColor;
        var center = new Point(pointer.Position.X * pitch - KeyGap / 2, pointer.Position.Y * pitch - KeyGap / 2);
        var radius = Math.Max(10, pitch * 0.24);

        context.DrawEllipse(new SolidColorBrush(color, 0.3 * opacity), new Pen(new SolidColorBrush(Colors.White, 0.95 * opacity), Math.Max(2, pitch * 0.035)), center, radius, radius);
        context.DrawEllipse(null, new Pen(new SolidColorBrush(color, opacity), Math.Max(1.5, pitch * 0.025)), center, radius + Math.Max(2, pitch * 0.035), radius + Math.Max(2, pitch * 0.035));
        context.DrawEllipse(new SolidColorBrush(Colors.White, opacity), null, center, Math.Max(2, pitch * 0.03), Math.Max(2, pitch * 0.03));
    }

    // ── Size ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The distance from one key's left edge to the next one's, in pixels.</summary>
    private double Pitch(double width)
    {
        var layout = Engine?.Layout;

        if (layout == null)
            return 0;

        var widest = MaxKeySize + KeyGap;

        return double.IsInfinity(width) ? widest : Math.Min(widest, (width + KeyGap) / layout.Width);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Engine?.Layout is not { } layout)
            return default;

        var pitch = Pitch(availableSize.Width);

        return new Size(layout.Width * pitch - KeyGap, layout.Rows * pitch - KeyGap);
    }

    private Rect KeyRect(KeyboardKey key, double pitch) =>
        new(key.X * pitch, key.Row * pitch, key.Width * pitch - KeyGap, key.RowSpan * pitch - KeyGap);

    // ── Drawing ─────────────────────────────────────────────────────────────────────────────────────

    public override void Render(DrawingContext context)
    {
        if (Engine is not { } engine)
            return;

        var layout = engine.Layout;
        var pitch = Pitch(Bounds.Width);
        var radius = Math.Max(4, pitch * 0.09);
        var typeface = new Typeface(GetValue(TextElement.FontFamilyProperty), FontStyle.Normal, FontWeight.Medium);
        var dual = engine.Mode == KeyboardInputMode.DualStick;
        var accent = AccentColor;
        var now = DateTime.UtcNow;

        foreach (var key in layout.Keys)
        {
            var rect = KeyRect(key, pitch);
            var shape = Shape(key, rect, pitch, radius);
            var isModifier = key.Kind != KeyKind.Character;

            var cursor = ShowSelection && !dual && ReferenceEquals(engine.Cursor.Key, key);
            var left = ShowSelection && dual && ReferenceEquals(engine.LeftHand.Key, key);
            var right = ShowSelection && dual && ReferenceEquals(engine.RightHand.Key, key);

            // The key
            var fill = cursor || left || right ? HighlightKeyBrush : isModifier && key.Kind != KeyKind.Space ? ModifierKeyBrush : KeyBrush;
            context.DrawGeometry(fill, null, shape);

            // On: a modifier, a dead key waiting
            if (engine.IsActive(key))
                context.DrawGeometry(new SolidColorBrush(accent, engine.IsLocked(key) ? 0.75 : 0.32), null, shape);

            // Just typed
            if (_flashes.TryGetValue(key.Index, out var flashed))
            {
                var t = (now - flashed).TotalMilliseconds / FlashLength.TotalMilliseconds;

                if (t < 1)
                    context.DrawGeometry(new SolidColorBrush(Colors.White, 0.22 * (1 - t)), null, shape);
            }

            // The edge, tinted by hand in the dual-stick mode so the halves read apart
            var edge = dual && ShowSelection && key.Hand != KeyHand.Both
                ? new SolidColorBrush(key.Hand == KeyHand.Left ? accent : RightHandColor, 0.28)
                : KeyBorderBrush;

            context.DrawGeometry(null, new Pen(edge, 1), shape);

            DrawLegend(context, engine, key, rect, pitch, typeface);

            if (cursor)
                Ring(context, key, rect, pitch, radius, accent);

            if (left)
                Ring(context, key, rect, pitch, radius, accent);

            if (right)
                Ring(context, key, rect, pitch, radius, RightHandColor);
        }

        // Over the keys, the pointers: where the controller's aimed, where each finger is
        if (ShowSelection)
        {
            foreach (var pointer in engine.Pointers)
                DrawPointer(context, pointer, pitch, now);
        }
    }

    private void Ring(DrawingContext context, KeyboardKey key, Rect rect, double pitch, double radius, Color color, string? badge = null, Typeface typeface = default)
    {
        var thickness = Math.Max(2, pitch * 0.04);
        var ring = Shape(key, rect.Inflate(thickness * 0.5 + 1), pitch, radius + thickness);

        context.DrawGeometry(null, new Pen(new SolidColorBrush(color), thickness), ring);

        if (badge == null)
            return;

        // Which trigger types it, in the corner
        var text = Text(badge, pitch * 0.17, Brushes.White, typeface, FontWeight.Bold);
        var size = new Size(text.Width + pitch * 0.12, text.Height + pitch * 0.02);
        var at = new Rect(rect.Right - size.Width + thickness, rect.Y - size.Height * 0.5, size.Width, size.Height);

        context.DrawRectangle(new SolidColorBrush(color), null, at, size.Height / 2, size.Height / 2);
        context.DrawText(text, new Point(at.X + (at.Width - text.Width) / 2, at.Y + (at.Height - text.Height) / 2));
    }

    private void DrawLegend(DrawingContext context, KeyboardEngine engine, KeyboardKey key, Rect rect, double pitch, Typeface typeface)
    {
        var foreground = Foreground ?? Brushes.White;
        var secondary = SecondaryForeground ?? Brushes.Gray;
        var accentBrush = new SolidColorBrush(AccentColor);

        switch (key.Kind)
        {
            case KeyKind.Character:
            {
                var legend = key.Legend!;
                var output = engine.Output(key);

                // Nothing at this level (AltGr on a key without a third character): the plain one, faint
                var main = output ?? legend.Normal;
                var text = Text(main, pitch * (TextWidth(main) > 1 ? 0.3 : 0.36), output == null ? new SolidColorBrush(Colors.Gray, 0.4) : foreground, typeface);

                context.DrawText(text, Centered(text, rect));

                // A symbol key's other character, top left, as on the keycap
                if (!legend.IsLetter && legend.Shifted is { } shifted && shifted != legend.Normal && engine.AltGr == ModifierState.Off)
                {
                    var other = main == shifted ? legend.Normal : shifted;
                    var small = Text(other, pitch * 0.2, secondary, typeface);
                    context.DrawText(small, new Point(rect.X + pitch * 0.1, rect.Y + pitch * 0.06));
                }

                // The AltGr character, bottom right, in the accent
                if (legend.AltGr is { } third && engine.AltGr == ModifierState.Off)
                {
                    var small = Text(third, pitch * 0.2, accentBrush, typeface);
                    context.DrawText(small, new Point(rect.Right - small.Width - pitch * 0.1, rect.Bottom - small.Height - pitch * 0.05));
                }

                break;
            }

            case KeyKind.Space:
            {
                var name = Text(engine.Layout.Name, pitch * 0.2, secondary, typeface);
                context.DrawText(name, Centered(name, rect));
                break;
            }

            case KeyKind.Layout:
            {
                var label = engine.NextLayout?.ShortName ?? string.Empty;
                var text = Text(label, pitch * 0.22, foreground, typeface);
                var icon = pitch * 0.3;
                var total = icon + pitch * 0.08 + text.Width;
                var x = rect.Center.X - total / 2;

                Icon(context, Icons.Globe, new Rect(x, rect.Center.Y - icon / 2, icon, icon), foreground);
                context.DrawText(text, new Point(x + icon + pitch * 0.08, rect.Center.Y - text.Height / 2));
                break;
            }

            case KeyKind.AltGr:
            {
                var text = Text("AltGr", pitch * 0.22, foreground, typeface);
                context.DrawText(text, Centered(text, rect));
                break;
            }

            default:
            {
                var geometry = key.Kind switch
                {
                    KeyKind.Backspace => Icons.Backspace,
                    KeyKind.Enter => Icons.Enter,
                    KeyKind.Tab => Icons.Tab,
                    KeyKind.CapsLock => Icons.CapsLock,
                    KeyKind.Shift => engine.Shift == ModifierState.Locked ? Icons.CapsLock : Icons.Shift,
                    KeyKind.CaretLeft => Icons.CaretLeft,
                    _ => Icons.CaretRight,
                };

                var size = pitch * 0.36;

                // The two-row Enter's icon sits in its upper part, where its label is on the real key
                var area = key.RowSpan > 1 ? new Rect(rect.X - key.UpperOverhang * pitch, rect.Y, rect.Width + key.UpperOverhang * pitch, pitch - KeyGap) : rect;

                Icon(context, geometry, new Rect(area.Center.X - size / 2, area.Center.Y - size / 2, size, size), foreground);
                break;
            }
        }
    }

    private static int TextWidth(string text) => new StringInfo(text).LengthInTextElements;

    private FormattedText Text(string text, double size, IBrush brush, Typeface typeface, FontWeight? weight = null) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            weight is { } w ? new Typeface(typeface.FontFamily, typeface.Style, w) : typeface, Math.Max(1, size), brush);

    private static Point Centered(FormattedText text, Rect rect) =>
        new(rect.Center.X - text.Width / 2, rect.Center.Y - text.Height / 2);

    private static void Icon(DrawingContext context, Geometry geometry, Rect rect, IBrush brush)
    {
        // The icons are Phosphor's, drawn on a 256 grid with 16 wide strokes
        var scale = rect.Width / 256;

        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(rect.X, rect.Y)))
            context.DrawGeometry(null, new Pen(brush, 16, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }

    /// <summary>A key's outline: a rounded rectangle, or the two-row Enter's L.</summary>
    private Geometry Shape(KeyboardKey key, Rect rect, double pitch, double radius)
    {
        if (key.RowSpan == 1 || key.UpperOverhang <= 0)
            return new RectangleGeometry(rect, radius, radius);

        var overhang = key.UpperOverhang * pitch;
        // Where the upper part ends, kept the same distance out when the outline is grown for a ring
        var upperBottom = rect.Y + pitch - KeyGap + (rect.Height - (key.RowSpan * pitch - KeyGap));

        return RoundedPolygon(
        [
            new Point(rect.X - overhang, rect.Y),
            new Point(rect.Right, rect.Y),
            new Point(rect.Right, rect.Bottom),
            new Point(rect.X, rect.Bottom),
            new Point(rect.X, upperBottom),
            new Point(rect.X - overhang, upperBottom),
        ], radius);
    }

    private static Geometry RoundedPolygon(IReadOnlyList<Point> points, double radius)
    {
        var geometry = new StreamGeometry();

        using var context = geometry.Open();

        for (var i = 0; i < points.Count; i++)
        {
            var previous = points[(i + points.Count - 1) % points.Count];
            var corner = points[i];
            var next = points[(i + 1) % points.Count];

            var into = Toward(corner, previous, radius);
            var outOf = Toward(corner, next, radius);

            if (i == 0)
                context.BeginFigure(into, true);
            else
                context.LineTo(into);

            context.QuadraticBezierTo(corner, outOf);
        }

        context.EndFigure(true);
        return geometry;
    }

    private static Point Toward(Point from, Point to, double distance)
    {
        var vector = to - from;
        var length = Math.Sqrt(vector.X * vector.X + vector.Y * vector.Y);

        if (length == 0)
            return from;

        distance = Math.Min(distance, length / 2);
        return from + vector * (distance / length);
    }

    // ── Pointer ─────────────────────────────────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (Engine is not { } engine)
            return;

        var pitch = Pitch(Bounds.Width);
        var point = e.GetPosition(this);

        var key = engine.Layout.Keys.FirstOrDefault(k => Shape(k, KeyRect(k, pitch), pitch, 0).FillContains(point));

        if (key == null)
            return;

        engine.Point(key);
        engine.Press(key);
        e.Handled = true;
    }

    private static class Icons
    {
        public static readonly Geometry Shift = StreamGeometry.Parse("M32,120l96-96,96,96H176v88a8,8,0,0,1-8,8H88a8,8,0,0,1-8-8V120Z");
        public static readonly Geometry CapsLock = StreamGeometry.Parse("M32,120 L128,24 L224,120 L176,120 L176,184 L80,184 L80,120 L32,120 Z M176,216 L80,216");
        public static readonly Geometry Backspace = StreamGeometry.Parse("M61.67,204.12,16,128,61.67,51.88A8,8,0,0,1,68.53,48H216a8,8,0,0,1,8,8V200a8,8,0,0,1-8,8H68.53A8,8,0,0,1,61.67,204.12Z M160,104 L112,152 M160,152 L112,104");
        public static readonly Geometry Enter = StreamGeometry.Parse("M200,64 L200,152 L56,152 M96,112 L56,152 L96,192");
        public static readonly Geometry Tab = StreamGeometry.Parse("M32,128 L184,128 M112,56 L184,128 L112,200 M216,40 L216,216");
        public static readonly Geometry Globe = StreamGeometry.Parse("M128,32 A96,96 0 1 0 128,224 A96,96 0 1 0 128,32 Z M168,128c0,64-40,96-40,96s-40-32-40-96,40-96,40-96S168,64,168,128Z M37.46,96 L218.54,96 M37.46,160 L218.54,160");
        public static readonly Geometry CaretLeft = StreamGeometry.Parse("M160,208 L80,128 L160,48");
        public static readonly Geometry CaretRight = StreamGeometry.Parse("M96,48 L176,128 L96,208");
    }
}
