using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Platform;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IConnectionClient _connectionClient;
    private readonly AuthenticationService _authenticationService;
    private readonly SettingsProvider<Settings.Settings> _settingsProvider;
    private readonly ILogger<MainWindowViewModel> _logger;
    private volatile bool _requiresSignIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLogoVisible))]
    private ViewModelBase _currentView;

    [ObservableProperty]
    private string _title = "LANCommander Launcher";

    [ObservableProperty]
    private bool _isShellActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBigScreenMode))]
    private bool _isBigScreenMode;

    public bool IsNotBigScreenMode => !IsBigScreenMode;

    /// <summary>The launcher version the server offers, shown as a badge beside the profile button.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateAvailable), nameof(UpdateToolTip))]
    private string? _availableUpdateVersion;

    public bool IsUpdateAvailable => AvailableUpdateVersion != null;

    public string UpdateToolTip => $"LANCommander {AvailableUpdateVersion} is available. Click to update.";

    /// <summary>Status items (battery/volume/time) shown in the title bar in big screen mode.</summary>
    public BigScreenStatusViewModel StatusBar { get; }

    public bool IsLogoVisible => CurrentView != ServerSelectionViewModel && CurrentView != LoginViewModel;
    public bool ShowTitlebarTint => !IsShellActive || ShellViewModel.IsTitlebarTinted;

    public event EventHandler? BigScreenModeChanged;
    public event EventHandler? ExitLauncherRequested;

    [RelayCommand]
    private void EnterBigScreenMode()
    {
        IsBigScreenMode = true;
        _settingsProvider.Update(s => s.Window.BigScreenMode = true);
        BigScreenModeChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ExitBigScreenMode()
    {
        IsBigScreenMode = false;
        _settingsProvider.Update(s => s.Window.BigScreenMode = false);
        BigScreenModeChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private Task InstallUpdateAsync() => _serviceProvider.GetRequiredService<UpdateInstaller>().InstallAsync();

    [RelayCommand]
    private void ExitLauncher()
    {
        ExitLauncherRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnCurrentViewChanged(ViewModelBase? oldValue, ViewModelBase newValue)
    {
        if (oldValue == ServerSelectionViewModel && newValue != ServerSelectionViewModel)
            ServerSelectionViewModel.OnHidden();
        else if (newValue == ServerSelectionViewModel && oldValue != ServerSelectionViewModel)
            ServerSelectionViewModel.OnShown();
    }

    partial void OnCurrentViewChanged(ViewModelBase value)
    {
        IsShellActive = value is ShellViewModel;
        OnPropertyChanged(nameof(ShowTitlebarTint));
    }

    partial void OnIsBigScreenModeChanged(bool value)
    {
        if (value)
            StatusBar.Start();
        else
            StatusBar.Stop();
    }

    public SplashViewModel SplashViewModel { get; }
    public ServerSelectionViewModel ServerSelectionViewModel { get; }
    public LoginViewModel LoginViewModel { get; }
    public ShellViewModel ShellViewModel { get; }

    public MainWindowViewModel(
        IServiceProvider serviceProvider,
        IConnectionClient connectionClient,
        AuthenticationService authenticationService,
        SettingsProvider<Settings.Settings> settingsProvider)
    {
        _serviceProvider = serviceProvider;
        _connectionClient = connectionClient;
        _authenticationService = authenticationService;
        _settingsProvider = settingsProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<MainWindowViewModel>>();

        StatusBar = new BigScreenStatusViewModel(
            serviceProvider.GetRequiredService<IBatteryService>(),
            serviceProvider.GetRequiredService<IVolumeService>());

        SplashViewModel = new SplashViewModel();
        ServerSelectionViewModel = new ServerSelectionViewModel(connectionClient, settingsProvider, serviceProvider.GetRequiredService<BeaconClient>());
        LoginViewModel = new LoginViewModel(connectionClient, authenticationService, serviceProvider.GetRequiredService<AuthenticationClient>(), settingsProvider);
        ShellViewModel = new ShellViewModel(serviceProvider);

        // Propagate shell titlebar tint changes
        ShellViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.IsTitlebarTinted))
                OnPropertyChanged(nameof(ShowTitlebarTint));
        };

        // Wire up navigation events
        ServerSelectionViewModel.ServerConnected += OnServerConnected;
        LoginViewModel.LoginSucceeded += OnLoginSucceeded;
        LoginViewModel.ChangeServerRequested += OnChangeServerRequested;
        ShellViewModel.LogoutRequested += OnLogoutRequested;
        serviceProvider.GetRequiredService<AuthenticationSession>().SessionExpired += OnSessionExpired;

        // The update badge follows the update service, which checks on its own threads
        var updateService = serviceProvider.GetRequiredService<UpdateService>();

        // An update downloaded in an earlier session is already waiting
        _availableUpdateVersion = updateService.IsUpdateAvailable ? updateService.AvailableVersion : null;

        updateService.StateChanged += (_, _) => Dispatcher.UIThread.Post(() =>
            AvailableUpdateVersion = updateService.IsUpdateAvailable ? updateService.AvailableVersion : null);

        // Start with splash screen
        _currentView = SplashViewModel;

        // Restore big screen mode from settings or command line
        if (settingsProvider.CurrentValue.Window.BigScreenMode)
            _isBigScreenMode = true;
    }

    /// <summary>
    /// Enables big screen mode from an external source (e.g. command line).
    /// Must be called before InitializeAsync so the event fires after the window is ready.
    /// </summary>
    public void SetBigScreenMode()
    {
        _isBigScreenMode = true;
    }

    public async Task InitializeAsync()
    {
        // Big screen mode may have been restored from settings / command line by setting the backing
        // field directly (which doesn't fire OnIsBigScreenModeChanged), so start polling here too.
        if (IsBigScreenMode)
            StatusBar.Start();

        SplashViewModel.UpdateStatus("Checking connection...");
        
        // Check if we have a saved server address and valid token
        var settings = _settingsProvider.CurrentValue;
        
        if (settings.Authentication?.ServerAddress != null)
        {
            SplashViewModel.UpdateStatus("Connecting to server...");
            // Probe the saved address before discovery or RPC connection attempts.
            var serverOnline = await _connectionClient.PingAsync(settings.Authentication.ServerAddress);

            if (serverOnline)
            {
                try
                {
                    await _connectionClient.UpdateServerAddressAsync(settings.Authentication.ServerAddress.ToString());
                }
                catch (InvalidAddressException ex)
                {
                    _logger.LogWarning(ex, "Saved server became unreachable during connection");
                    serverOnline = false;
                }
            }

            if (!serverOnline)
                await _connectionClient.EnableOfflineModeAsync();
            
            if (_authenticationService.HasStoredCredentials())
            {
                if (serverOnline)
                {
                    var signedIn = false;

                    try
                    {
                        SplashViewModel.UpdateStatus("Authenticating...");
                        // Try to login with stored credentials
                        await _authenticationService.Login();
                        signedIn = true;
                    }
                    catch (AuthFailedException ex)
                    {
                        LoginViewModel.StatusMessage = ex.Message;
                        LoginViewModel.HasError = true;
                        _logger.LogWarning(ex, "Stored authentication session is no longer valid");
                    }
                    catch (Exception ex) when (_requiresSignIn)
                    {
                        _logger.LogWarning(ex, "Signing in with the stored session failed after it expired");
                    }
                    catch (Exception ex)
                    {
                        // The session wasn't refused, the sign-in just didn't get through (network, server error,
                        // hub). The stored session still opens the cached library, as when the server is unreachable,
                        // and the launcher signs in once the server answers properly.
                        _logger.LogWarning(ex, "Could not sign in with the stored session, starting in offline mode");
                        await _connectionClient.EnableOfflineModeAsync();
                        await StartOfflineAsync("Could not sign in, starting in offline mode...");
                        return;
                    }

                    if (signedIn && !_requiresSignIn)
                    {
                        SplashViewModel.UpdateStatus("Loading library...");
                        // Token is valid - go directly to shell in online mode
                        ShellViewModel.SetOfflineMode(false);
                        await ShellViewModel.InitializeAsync();
                        if (!_requiresSignIn)
                            CurrentView = ShellViewModel;
                        return;
                    }
                }
                else
                {
                    // Server offline but we have stored credentials - go to shell in offline mode
                    _logger.LogInformation("Server unreachable, starting in offline mode with stored credentials");
                    await StartOfflineAsync("Server offline, starting in offline mode...");
                    return;
                }
            }

            // We have a server but no valid token - go to login
            // If server is offline and no credentials, user stays on login (can't proceed)
            LoginViewModel.ServerAddress = settings.Authentication.ServerAddress.ToString();
            LoginViewModel.IsServerOffline = !serverOnline;
            
            if (serverOnline)
                await LoginViewModel.LoadAuthenticationProvidersAsync();

            CurrentView = LoginViewModel;

            if (serverOnline)
                await LoginViewModel.TryAutoRedirectToProviderAsync();

            return;
        }
        
        // No saved server - show server selection
        CurrentView = ServerSelectionViewModel;
    }

    /// <summary>Opens the cached library offline and signs in once the server answers.</summary>
    private async Task StartOfflineAsync(string status)
    {
        SplashViewModel.UpdateStatus(status);
        ShellViewModel.SetOfflineMode(true);
        await ShellViewModel.InitializeAsync();
        CurrentView = ShellViewModel;
        ShellViewModel.WaitForServer();
    }

    // Both handlers are async void (event signatures), so nothing may escape them: an exception would take the
    // launcher down mid sign-in. Each still ends on a screen the user can act on.

    private async void OnServerConnected(object? sender, EventArgs e) => await ShowSignInForConnectedServerAsync();

    private async Task ShowSignInForConnectedServerAsync()
    {
        try
        {
            LoginViewModel.ServerAddress = _connectionClient.GetServerAddress()?.ToString() ?? string.Empty;
            LoginViewModel.IsServerOffline = false;
            await LoginViewModel.LoadAuthenticationProvidersAsync();
        }
        catch (Exception ex)
        {
            // Password sign-in still works without the provider list
            _logger.LogError(ex, "Could not load the sign-in options for the server");
        }

        CurrentView = LoginViewModel;

        try
        {
            await LoginViewModel.TryAutoRedirectToProviderAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not redirect to the server's sign-in provider");
        }
    }

    private async void OnLoginSucceeded(object? sender, EventArgs e) => await EnterShellAfterSignInAsync();

    private async Task EnterShellAfterSignInAsync()
    {
        _requiresSignIn = false;
        // Show the splash screen with a loading message while initializing
        SplashViewModel.UpdateStatus("Loading library...");
        CurrentView = SplashViewModel;

        try
        {
            // Initialize shell fully before switching view to avoid rendering uninitialized state
            ShellViewModel.SetOfflineMode(false);
            await ShellViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            // Otherwise the splash would stay up for good. Signing in again rebuilds the shell from scratch.
            _logger.LogError(ex, "Could not load the launcher after signing in");

            if (!_requiresSignIn)
            {
                LoginViewModel.StatusMessage = "Signed in, but the library could not be loaded. Please try again.";
                LoginViewModel.HasError = true;
                CurrentView = LoginViewModel;
            }

            return;
        }

        if (!_requiresSignIn)
            CurrentView = ShellViewModel;
    }

    private void OnSessionExpired(object? sender, EventArgs e)
    {
        _requiresSignIn = true;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (!_requiresSignIn)
                    return;

                LoginViewModel.ResetForSignIn("Your session has expired. Please sign in again.", isError: true);
                CurrentView = LoginViewModel;
                await _connectionClient.DisconnectAsync();
                await LoginViewModel.LoadAuthenticationProvidersAsync();
                LoginViewModel.AutoRedirectToProvider = false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not finish returning to sign-in after the session expired");
            }
        });
    }

    private void OnChangeServerRequested(object? sender, EventArgs e)
    {
        CurrentView = ServerSelectionViewModel;
    }

    private async void OnLogoutRequested(object? sender, EventArgs e)
    {
        _requiresSignIn = false;

        try
        {
            LoginViewModel.ResetForSignIn();
            CurrentView = LoginViewModel;

            await LoginViewModel.LoadAuthenticationProvidersAsync();

            LoginViewModel.AutoRedirectToProvider = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not finish returning to sign-in after signing out");
        }
    }
}
