using Avalonia.Controls;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenProviderView : UserControl, IBigScreenPageView
{
    public BigScreenProviderView()
    {
        InitializeComponent();

        // The picture the profiles were over
        Loaded += (_, _) => ViewBackground.ApplyKept(BackgroundImage);
    }

    // Nothing to move between: A, Y and B do it all
    public void FocusDefault() { }
}
