using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BluetoothDeviceRow : UserControl
{
    /// <summary>Pair is the accent button, as the one thing to do with a new device; the rest are plain.</summary>
    public static readonly IValueConverter ActionBackground = new FuncValueConverter<bool, IBrush>(pair =>
        pair ? new SolidColorBrush(Color.Parse("#177DDC")) : new SolidColorBrush(Color.Parse("#282828")));

    public BluetoothDeviceRow()
    {
        InitializeComponent();
    }
}
