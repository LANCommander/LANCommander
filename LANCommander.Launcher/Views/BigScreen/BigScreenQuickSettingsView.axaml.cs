using Avalonia.Controls;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenQuickSettingsView : UserControl, IBigScreenPageView
{
    public BigScreenQuickSettingsView()
    {
        InitializeComponent();
    }

    public void FocusDefault() => BigScreenShellView.FocusFirst(this);
}
