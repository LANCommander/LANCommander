using Avalonia.Controls;
using Avalonia.Input;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenDownloadsView : UserControl, IBigScreenPageView
{
    public BigScreenDownloadsView()
    {
        InitializeComponent();

        // The page's X and Y act on whichever row has focus
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (DataContext is BigScreenDownloadsViewModel vm && (e.Source as Control)?.DataContext is InstallQueueItemViewModel item)
                vm.FocusedItem = item;
        });
    }

    public void FocusDefault() => BigScreenShellView.FocusFirst(this);
}
