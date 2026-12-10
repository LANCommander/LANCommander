using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LANCommander.Launcher.ViewModels;

public partial class SplashViewModel : ViewModelBase
{
    [ObservableProperty]
    private string _statusMessage = "Starting...";

    [ObservableProperty]
    private bool _isLoading = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorMessage;

    public bool HasError => ErrorMessage != null;

    private Func<Task>? _retry;

    public void UpdateStatus(string message)
    {
        StatusMessage = message;
    }

    /// <summary>
    /// Startup stopped: shows why, in place of the progress, with a Retry that runs <paramref name="retry"/>.
    /// Without this the splash would sit there with nothing to do but restart the launcher.
    /// </summary>
    public void ShowError(string message, Func<Task> retry)
    {
        _retry = retry;
        IsLoading = false;
        ErrorMessage = message;
    }

    [RelayCommand]
    private async Task RetryAsync()
    {
        if (_retry is not { } retry)
            return;

        _retry = null;
        ErrorMessage = null;
        IsLoading = true;

        await retry();
    }
}
