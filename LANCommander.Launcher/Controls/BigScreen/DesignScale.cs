using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LANCommander.Launcher.Controls.BigScreen;

/// <summary>
/// Lays its child out at <see cref="DesignWidth"/> and scales it to fill the width it's given, letting
/// the height follow. Big screen mode is drawn at a fixed design size (1920 for a TV, 1280 for a
/// handheld), so a 4K TV or a 1200-wide handheld shows the same screen, just sharper or smaller.
/// </summary>
public class DesignScale : Decorator
{
    public static readonly StyledProperty<double> DesignWidthProperty =
        AvaloniaProperty.Register<DesignScale, double>(nameof(DesignWidth), 1920);

    static DesignScale()
    {
        AffectsMeasure<DesignScale>(DesignWidthProperty);
        ClipToBoundsProperty.OverrideDefaultValue<DesignScale>(true);
    }

    public double DesignWidth
    {
        get => GetValue(DesignWidthProperty);
        set => SetValue(DesignWidthProperty, value);
    }

    /// <summary>The scale applied: screen width over design width.</summary>
    public double Scale { get; private set; } = 1;

    private double ScaleFor(Size size) =>
        double.IsInfinity(size.Width) || size.Width <= 0 || DesignWidth <= 0 ? 1 : size.Width / DesignWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child == null)
            return default;

        var scale = ScaleFor(availableSize);
        var height = double.IsInfinity(availableSize.Height) ? double.PositiveInfinity : availableSize.Height / scale;

        Child.Measure(new Size(DesignWidth, height));

        return new Size(
            double.IsInfinity(availableSize.Width) ? Child.DesiredSize.Width : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? Child.DesiredSize.Height * scale : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child == null)
            return finalSize;

        Scale = ScaleFor(finalSize);

        Child.Arrange(new Rect(0, 0, DesignWidth, finalSize.Height / Scale));
        Child.RenderTransformOrigin = RelativePoint.TopLeft;
        Child.RenderTransform = Math.Abs(Scale - 1) < 0.0001 ? null : new ScaleTransform(Scale, Scale);

        return finalSize;
    }
}
