using CommunityToolkit.Mvvm.ComponentModel;

namespace LANCommander.Launcher.ViewModels;

public partial class SplashViewModel : ViewModelBase
{
    [ObservableProperty]
    private string _statusMessage = Localize(Strings.Shell.Startup.Starting);

    [ObservableProperty]
    private bool _isLoading = true;

    /// <summary>Laid out for across the room, at big screen mode's scale, rather than for a desk.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDesktop))]
    private bool _isBigScreen;

    public bool IsDesktop => !IsBigScreen;

    /// <summary>The width big screen mode lays out for: a TV's 1920, or a handheld's 1280 so it reads larger.</summary>
    [ObservableProperty]
    private double _designWidth = 1920;

    public void UpdateStatus(string message)
    {
        StatusMessage = message;
    }
}
