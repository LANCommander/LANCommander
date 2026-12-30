using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Platform;
using LANCommander.Launcher.ViewModels.BigScreen;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Services;
using Microsoft.EntityFrameworkCore;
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
    [NotifyPropertyChangedFor(nameof(IsLogoVisible), nameof(DisplayedView), nameof(IsBigScreenShellActive))]
    private ViewModelBase _currentView;

    private BigScreenShellViewModel? _bigScreen;

    /// <summary>Big screen mode's own shell, over the same child view models as the desktop shell.</summary>
    public BigScreenShellViewModel BigScreen => _bigScreen ??= new BigScreenShellViewModel(
        _serviceProvider, ShellViewModel, StatusBar, () => ExitBigScreenModeCommand.Execute(null));

    /// <summary>
    /// What the window shows: the big screen shell in place of the desktop one while in big screen
    /// mode, signing in on its own pages too. The splash screen lays itself out for big screen mode.
    /// </summary>
    public ViewModelBase DisplayedView => IsBigScreenShellActive ? BigScreen : CurrentView;

    /// <summary>Whether the big screen shell is showing, which draws its own top strip in place of the title bar.</summary>
    public bool IsBigScreenShellActive => IsBigScreenMode && (CurrentView is ShellViewModel || CurrentView == LoginViewModel);

    [ObservableProperty]
    private string _title = "LANCommander Launcher";

    [ObservableProperty]
    private bool _isShellActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBigScreenMode), nameof(DisplayedView), nameof(IsBigScreenShellActive))]
    private bool _isBigScreenMode;

    public bool IsNotBigScreenMode => !IsBigScreenMode;

    /// <summary>The launcher version the server offers, shown as a badge beside the profile button.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateAvailable), nameof(UpdateToolTip))]
    private string? _availableUpdateVersion;

    public bool IsUpdateAvailable => AvailableUpdateVersion != null;

    public string UpdateToolTip => Localize(Strings.Updates.AvailableTooltip, AvailableUpdateVersion);

    /// <summary>Status items (battery/volume/time) shown in the title bar in big screen mode.</summary>
    public BigScreenStatusViewModel StatusBar { get; }

    public bool IsLogoVisible => CurrentView != LoginViewModel;

    // The sign-in screen darkens its own top edge, under its own title
    public bool ShowTitlebarTint => CurrentView != LoginViewModel && (!IsShellActive || ShellViewModel.IsTitlebarTinted);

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

    partial void OnCurrentViewChanged(ViewModelBase value)
    {
        IsShellActive = value is ShellViewModel;
        OnPropertyChanged(nameof(ShowTitlebarTint));
        UpdateBigScreenPage();
    }

    partial void OnIsBigScreenModeChanged(bool value)
    {
        UpdateSplashLayout();
        UpdateBigScreenPage();

        if (value)
            StatusBar.Start();
        else
            StatusBar.Stop();
    }

    public SplashViewModel SplashViewModel { get; }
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
        LoginViewModel = new LoginViewModel(
            connectionClient, authenticationService, serviceProvider.GetRequiredService<AuthenticationClient>(),
            settingsProvider, serviceProvider.GetRequiredService<BeaconClient>());
        ShellViewModel = new ShellViewModel(serviceProvider);

        // Propagate shell titlebar tint changes
        ShellViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.IsTitlebarTinted))
                OnPropertyChanged(nameof(ShowTitlebarTint));
        };

        // Wire up navigation events
        LoginViewModel.LoginSucceeded += OnLoginSucceeded;
        LoginViewModel.PlayOfflineRequested += OnPlayOfflineRequested;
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

        UpdateSplashLayout();
    }

    /// <summary>
    /// Enables big screen mode from an external source (e.g. command line).
    /// Must be called before InitializeAsync so the event fires after the window is ready.
    /// </summary>
    public void SetBigScreenMode()
    {
        _isBigScreenMode = true;
        UpdateSplashLayout();
    }

    /// <summary>
    /// The big screen shell's pages follow the window: its sign-in while signing in, and the library
    /// once signed in, if it was signing in before.
    /// </summary>
    private void UpdateBigScreenPage()
    {
        if (!IsBigScreenMode)
            return;

        if (CurrentView == LoginViewModel)
            BigScreen.ShowSignIn(LoginViewModel);
        else if (CurrentView is ShellViewModel && _bigScreen is { IsSigningIn: true })
            _bigScreen.ShowHome();
    }

    /// <summary>The loading screen follows big screen mode, and its TV or handheld layout.</summary>
    private void UpdateSplashLayout()
    {
        SplashViewModel.IsBigScreen = IsBigScreenMode;
        SplashViewModel.DesignWidth = _settingsProvider.CurrentValue.BigScreen.Layout == Settings.BigScreenLayout.Handheld ? 1280 : 1920;
    }

    public async Task InitializeAsync()
    {
        // Big screen mode may have been restored from settings / command line by setting the backing
        // field directly (which doesn't fire OnIsBigScreenModeChanged), so start polling here too.
        if (IsBigScreenMode)
            StatusBar.Start();

        SplashViewModel.UpdateStatus(Localize(Strings.Shell.Startup.CheckingConnection));

        // A profile that didn't ask to stay signed in starts every launch signed out
        _authenticationService.ForgetSessionsNotKept();

        // The active profile's server, which the shared address may not be if the sign-in screen
        // was last looking at another profile's
        var settings = _settingsProvider.CurrentValue;
        var serverAddress = _authenticationService.GetActiveProfile()?.ServerAddress ?? settings.Authentication?.ServerAddress;

        if (serverAddress == null)
        {
            // First launch: nobody has signed in here, so the sign-in screen opens on adding a profile
            await ShowLoginAsync(serverOnline: false, checkServer: false);
            return;
        }

        SplashViewModel.UpdateStatus(Localize(Strings.Shell.Startup.ConnectingToServer));
        // Probe the saved address before discovery or RPC connection attempts.
        var serverOnline = await _connectionClient.PingAsync(serverAddress);

        if (serverOnline)
        {
            try
            {
                await _connectionClient.UpdateServerAddressAsync(serverAddress.ToString());
            }
            catch (InvalidAddressException ex)
            {
                _logger.LogWarning(ex, "Saved server became unreachable during connection");
                serverOnline = false;
            }
        }

        if (!serverOnline)
            await _connectionClient.EnableOfflineModeAsync();

        string? signInError = null;

        // Choosing a profile at every launch: the sign-in screen opens on the last one used, where a
        // stored session is one Continue (or Play offline) away
        var chooseProfile = settings.Authentication?.AlwaysShowProfileSelection == true;

        if (!chooseProfile && _authenticationService.HasStoredCredentials())
        {
            if (serverOnline)
            {
                var signedIn = false;

                try
                {
                    SplashViewModel.UpdateStatus(Localize(Strings.Shell.Startup.Authenticating));
                    // Try to login with stored credentials
                    await _authenticationService.Login();
                    signedIn = true;
                }
                catch (AuthFailedException ex)
                {
                    signInError = ex.Message;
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
                    await StartOfflineAsync(Localize(Strings.Shell.Startup.SignInFailedOffline));
                    return;
                }

                if (signedIn && !_requiresSignIn)
                {
                    SplashViewModel.UpdateStatus(Localize(Strings.Shell.Startup.LoadingLibrary));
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
                await StartOfflineAsync(Localize(Strings.Shell.Startup.StartingOffline));
                return;
            }
        }

        // We have a server but no valid token - go to login
        // If server is offline and no credentials, user stays on login (can't proceed)
        await ShowLoginAsync(serverOnline, checkServer: true, signInError);
    }

    /// <summary>
    /// Opens the sign-in screen on the profile used last, with the server's sign-in options loaded.
    /// </summary>
    private async Task ShowLoginAsync(bool serverOnline, bool checkServer, string? error = null, bool autoRedirect = true)
    {
        LoginViewModel.LoadProfiles();

        if (checkServer)
        {
            LoginViewModel.ServerAddress = _connectionClient.GetServerAddress()?.ToString() ?? LoginViewModel.ServerAddress;
            LoginViewModel.IsServerOffline = !serverOnline;
            if (LoginViewModel.SelectedProfile != null)
                LoginViewModel.SelectedProfile.ServerStatus = serverOnline ? ProfileServerStatus.Online : ProfileServerStatus.Unreachable;
        }

        if (error != null)
        {
            LoginViewModel.StatusMessage = error;
            LoginViewModel.HasError = true;
        }

        if (serverOnline)
        {
            try
            {
                await LoginViewModel.LoadAuthenticationProvidersAsync();
            }
            catch (Exception ex)
            {
                // Password sign-in still works without the provider list
                _logger.LogError(ex, "Could not load the sign-in options for the server");
            }
        }

        // Just signed out: the server's provider shouldn't take the player straight back in
        if (!autoRedirect)
            LoginViewModel.AutoRedirectToProvider = false;

        await CountInstalledGamesAsync();

        CurrentView = LoginViewModel;

        // The rest of the screen fills in after it's showing: which servers answer, and what's on the network
        _ = LoginViewModel.CheckProfileServersAsync();

        if (LoginViewModel.IsAddingProfile && LoginViewModel.DiscoverServers)
            _ = LoginViewModel.ScanAsync();

        if (serverOnline && autoRedirect)
        {
            try
            {
                await LoginViewModel.TryAutoRedirectToProviderAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not redirect to the server's sign-in provider");
            }
        }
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

    private async void OnLoginSucceeded(object? sender, EventArgs e) => await EnterShellAfterSignInAsync();

    private async Task EnterShellAfterSignInAsync()
    {
        _requiresSignIn = false;
        await ResumeDownloadsAsync();
        Views.ViewBackground.Release();
        // Show the splash screen with a loading message while initializing
        SplashViewModel.UpdateStatus(Localize(Strings.Shell.Startup.LoadingLibrary));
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

    private async void OnPlayOfflineRequested(object? sender, EventArgs e)
    {
        try
        {
            _requiresSignIn = false;
            await ResumeDownloadsAsync();
            SplashViewModel.UpdateStatus(Localize(Strings.Shell.Startup.StartingOffline));
            CurrentView = SplashViewModel;

            await _connectionClient.EnableOfflineModeAsync();

            ShellViewModel.SetOfflineMode(true);
            await ShellViewModel.InitializeAsync();
            CurrentView = ShellViewModel;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not open the library offline");
            CurrentView = LoginViewModel;
        }
    }

    /// <summary>Carries on with the downloads this profile left paused when it signed out.</summary>
    private async Task ResumeDownloadsAsync()
    {
        try
        {
            if (_authenticationService.GetActiveProfile() is { } profile)
                await _serviceProvider.GetRequiredService<InstallService>().ResumeAsync(profile.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not resume the profile's paused downloads");
        }
    }

    /// <summary>How many games are installed here, for what the sign-in screen says still works offline.</summary>
    private async Task CountInstalledGamesAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var games = scope.ServiceProvider.GetRequiredService<Launcher.Data.DatabaseContext>().Games!;

            LoginViewModel.InstalledGameCount = await games.CountAsync(g => g.Installed);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not count the installed games");
        }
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

                LoginViewModel.LoadProfiles();
                LoginViewModel.IsServerOffline = false;
                LoginViewModel.ServerAddress = _connectionClient.GetServerAddress()?.ToString() ?? string.Empty;
                LoginViewModel.StatusMessage = Localize(Strings.Shell.Startup.SessionExpired);
                LoginViewModel.HasError = true;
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

    private async void OnLogoutRequested(object? sender, EventArgs e)
    {
        _requiresSignIn = false;

        try
        {
            await ShowLoginAsync(serverOnline: _connectionClient.GetServerAddress() != null && await _connectionClient.PingAsync(), checkServer: true, autoRedirect: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not open the sign-in screen");
            CurrentView = LoginViewModel;
        }
    }
}
