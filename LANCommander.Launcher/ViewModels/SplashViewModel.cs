using CommunityToolkit.Mvvm.ComponentModel;

namespace LANCommander.Launcher.ViewModels;

public partial class SplashViewModel : ViewModelBase
{
    [ObservableProperty]
    private string _statusMessage = Localize(Strings.Shell.Startup.Starting);

    [ObservableProperty]
    private bool _isLoading = true;

    public void UpdateStatus(string message)
    {
        StatusMessage = message;
    }
}
