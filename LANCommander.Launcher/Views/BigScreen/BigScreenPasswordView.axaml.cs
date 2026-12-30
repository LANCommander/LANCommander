using Avalonia.Controls;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenPasswordView : UserControl, IBigScreenPageView
{
    public BigScreenPasswordView()
    {
        InitializeComponent();

        // The picture the profiles were over
        Loaded += (_, _) => ViewBackground.ApplyKept(BackgroundImage);
    }

    public void FocusDefault() => BigScreenFocusHelper.Focus(Keyboard);
}
