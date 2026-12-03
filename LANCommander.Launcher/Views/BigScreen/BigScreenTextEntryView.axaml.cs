using Avalonia.Controls;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenTextEntryView : UserControl, IBigScreenPageView
{
    public BigScreenTextEntryView()
    {
        InitializeComponent();
    }

    public void FocusDefault() => BigScreenFocusHelper.Focus(Keyboard);
}
