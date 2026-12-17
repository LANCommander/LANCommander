using System;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LANCommander.Launcher.Controls.BigScreen;

/// <summary>Small converters for big screen mode's templates and views.</summary>
public static class BigScreenConverters
{
    /// <summary>A switch's knob: the track's height less a 3px inset on each side.</summary>
    public static readonly IValueConverter KnobSize = new FuncValueConverter<double, double>(height => Math.Max(0, height - 6));

    /// <summary>A 0-100 value as a 0-1 fraction, for proportional widths.</summary>
    public static readonly IValueConverter Percent = new FuncValueConverter<int, double>(value => Math.Clamp(value, 0, 100) / 100.0);

    /// <summary>Online green, offline grey, for status dots.</summary>
    public static readonly IValueConverter OnlineBrush = new FuncValueConverter<bool, IBrush>(online =>
        online ? new SolidColorBrush(Color.Parse("#52C41A")) : new SolidColorBrush(Color.Parse("#595959")));

    /// <summary>"P1", from a player number.</summary>
    public static readonly IValueConverter Player = new FuncValueConverter<int, string>(number => $"P{number}");

    /// <summary>"78%", or empty without a level.</summary>
    public static readonly IValueConverter BatteryText = new FuncValueConverter<int?, string>(percent => percent is { } p ? $"{p}%" : string.Empty);

    public static readonly IValueConverter HasValue = new FuncValueConverter<object?, bool>(value => value != null);

    /// <summary>"Bluetooth Â· Gamepad", "USB Â· Gamepad"</summary>
    public static readonly IValueConverter ControllerConnection = new FuncValueConverter<Input.ControllerConnection, string>(connection => connection switch
    {
        Input.ControllerConnection.Wireless => Localize(Strings.BigScreen.Controllers.Wireless),
        Input.ControllerConnection.Wired => Localize(Strings.BigScreen.Controllers.Wired),
        _ => Localize(Strings.BigScreen.Controllers.Gamepad),
    });

    /// <summary>Full strength when available, faded when the platform can't do it.</summary>
    public static readonly IValueConverter EnabledOpacity = new FuncValueConverter<bool, double>(enabled => enabled ? 1 : 0.45);

    /// <summary>Wi-Fi's icon on wireless, a network's otherwise.</summary>
    public static readonly IValueConverter NetworkIcon = new FuncValueConverter<bool, string>(wireless => wireless ? "WifiHigh" : "Network");

    /// <summary>An issue's mark: a tick once resolved, a warning while open.</summary>
    public static readonly IValueConverter IssueIcon = new FuncValueConverter<bool, string>(resolved => resolved ? "CheckCircle" : "WarningCircle");

    /// <summary>Green once resolved, amber while open.</summary>
    public static readonly IValueConverter IssueColor = new FuncValueConverter<bool, Color?>(resolved => resolved ? Color.Parse("#49AA19") : Color.Parse("#D89614"));

    /// <summary>
    /// A focus ring's corners, from the element's corners and the ring's margin: a ring standing off the
    /// element by its halo rounds by the element's radius plus that halo, so the two stay concentric. An
    /// inset ring (margin 0) takes the element's own corners.
    /// </summary>
    public static readonly IMultiValueConverter RingRadius = new FuncMultiValueConverter<object?, CornerRadius>(values =>
    {
        using var e = values.GetEnumerator();
        var radius = e.MoveNext() && e.Current is CornerRadius r ? r : default;
        var margin = e.MoveNext() && e.Current is Thickness m ? m : default;

        return new CornerRadius(
            Grow(radius.TopLeft, -Math.Min(margin.Left, margin.Top)),
            Grow(radius.TopRight, -Math.Min(margin.Right, margin.Top)),
            Grow(radius.BottomRight, -Math.Min(margin.Right, margin.Bottom)),
            Grow(radius.BottomLeft, -Math.Min(margin.Left, margin.Bottom)));

        static double Grow(double corner, double halo) => Math.Max(0, corner + Math.Max(0, halo));
    });
}
