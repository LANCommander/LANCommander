using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Models;
using LANCommander.Launcher.Services;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using AuthenticationProvider = LANCommander.SDK.Models.AuthenticationProvider;
using ErrorResponse = LANCommander.SDK.Models.ErrorResponse;

namespace LANCommander.Launcher.ViewModels;

/// <summary>
/// The sign-in screen: the profiles saved on this device beside one form, which either signs a
/// chosen profile back in or adds a new one.
/// </summary>
/// <remarks>
/// Adding a profile asks for the server and username first. The server then says how that account
/// signs in, a password or a linked provider, and the form asks for only that. A saved profile
/// remembers its method, so it goes straight there.
/// </remarks>
public partial class LoginViewModel : ViewModelBase, IDisposable
{
    private readonly IConnectionClient _connectionClient;
    private readonly AuthenticationService _authenticationService;
    private readonly AuthenticationClient _authenticationClient;
    private readonly SettingsProvider<Settings.Settings> _settingsProvider;
    private readonly BeaconClient? _beaconClient;
    private CancellationTokenSource? _discoveryToken;
    private CancellationTokenSource? _pollCts;
    private int _serverPreparation;
    private int _providerAttempt;
    private Uri? _browserUrl;

    /// <summary>The provider slugs the account signs in with; empty for a password.</summary>
    private List<string> _methodSlugs = new();

    /// <summary>
    /// Whether the add-profile form looks for servers on the network. Debug fixtures turn this off
    /// so a server that happens to be on the network never shows up in a screenshot.
    /// </summary>
    internal static bool DiscoverServers { get; set; } = true;

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private string _passwordConfirmation = string.Empty;

    /// <summary>The add-profile form is registering a new account.</summary>
    [ObservableProperty]
    private bool _isRegistering;

    /// <summary>The add-profile form knows who, and asks for how they sign in.</summary>
    [ObservableProperty]
    private bool _isChoosingMethod;

    [ObservableProperty]
    private string _passwordRequirements = string.Empty;

    [ObservableProperty]
    private bool _allowRegistration = true;

    [ObservableProperty]
    private bool _allowPassword = true;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasError;

    /// <summary>The server the form signs in to.</summary>
    [ObservableProperty]
    private string _serverAddress = string.Empty;

    [ObservableProperty]
    private bool _isServerOffline;

    [ObservableProperty]
    private bool _autoRedirectToProvider;

    /// <summary>The profile the form signs back in; null while adding a profile.</summary>
    [ObservableProperty]
    private LoginProfileViewModel? _selectedProfile;

    [ObservableProperty]
    private LoginServerOption? _selectedServer;

    [ObservableProperty]
    private string _otherServerAddress = string.Empty;

    [ObservableProperty]
    private bool _isOtherServerSelected;

    [ObservableProperty]
    private bool _staySignedIn = true;

    [ObservableProperty]
    private bool _isPasswordRevealed;

    /// <summary>The account signs in with a provider, but its owner chose to type a password.</summary>
    [ObservableProperty]
    private bool _usePasswordInstead;

    /// <summary>A provider's sign-in page is open in the browser; the form waits for it.</summary>
    [ObservableProperty]
    private bool _isWaitingForBrowser;

    [ObservableProperty]
    private AuthenticationProvider? _waitingProvider;

    /// <summary>How many games are installed here, for what playing offline on a big screen still offers.</summary>
    [ObservableProperty]
    private int _installedGameCount;

    /// <summary>Every provider the server offers.</summary>
    public ObservableCollection<AuthenticationProvider> AuthenticationProviders { get; } = new();

    /// <summary>The providers the account signs in with, one button each.</summary>
    public ObservableCollection<AuthenticationProvider> MethodProviders { get; } = new();

    public ObservableCollection<LoginProfileViewModel> Profiles { get; } = new();

    public ObservableCollection<LoginServerOption> Servers { get; } = new();

    public bool IsAddingProfile => SelectedProfile == null;

    public bool HasProfiles => Profiles.Count > 0;

    /// <summary>What the chosen server is called, for "Sign in to HQ".</summary>
    public string CurrentServerName
    {
        get
        {
            if (SelectedProfile != null)
                return SelectedProfile.ServerName;

            if (IsOtherServerSelected || SelectedServer == null)
                return String.IsNullOrWhiteSpace(OtherServerAddress) ? string.Empty : OtherServerAddress.Trim();

            return SelectedServer.Name;
        }
    }

    /// <summary>Where the chosen server is, as typed into an address bar.</summary>
    public string CurrentServerHost
    {
        get
        {
            if (SelectedProfile != null)
                return SelectedProfile.ServerHost;

            if (IsOtherServerSelected || SelectedServer == null)
                return String.IsNullOrWhiteSpace(OtherServerAddress) ? string.Empty : OtherServerAddress.Trim();

            return SelectedServer.DisplayAddress;
        }
    }

    /// <summary>A typed-in server is named by its address; saying it twice adds nothing.</summary>
    public bool ShowServerHost => !String.IsNullOrEmpty(CurrentServerHost) && CurrentServerHost != CurrentServerName;

    /// <summary>The address beside the server's name, or nothing when it would only repeat it.</summary>
    public string DisplayServerHost => ShowServerHost ? CurrentServerHost : string.Empty;

    public string SignInToServerLabel => String.IsNullOrEmpty(CurrentServerName)
        ? Localize(Strings.Authentication.Login.SignIn)
        : Localize(Strings.Authentication.Profiles.SignInTo, CurrentServerName);

    public string NewToServerLabel => Localize(Strings.Authentication.Profiles.NewTo, CurrentServerName);

    /// <summary>Who the form signs in: the chosen profile, or the username typed for a new one.</summary>
    public string IdentityTitle => SelectedProfile?.DisplayName ?? Username.Trim();

    /// <summary>Who and where are known: a saved profile, or a new one past its username.</summary>
    public bool IsIdentityKnown => SelectedProfile != null || (IsChoosingMethod && !IsRegistering);

    /// <summary>"Add profile", over the server list or a provider-only server's wait.</summary>
    public bool ShowAddTitle => IsAddingProfile && !IsIdentityKnown && !IsRegistering;

    /// <summary>A new profile's first step: which server, and who.</summary>
    public bool ShowUsernameStep => ShowAddTitle && !IsWaitingForBrowser;

    /// <summary>The server has no passwords, so nobody needs a username: only its providers.</summary>
    public bool IsProviderOnlyServer => !AllowPassword && AuthenticationProviders.Count > 0;

    public bool ShowUsernameField => ShowUsernameStep && !IsProviderOnlyServer;

    public bool ShowProviderOnly => ShowUsernameStep && IsProviderOnlyServer;

    public bool ShowRegisterLink => ShowUsernameField && AllowRegistration;

    public bool ShowRegisterStep => IsAddingProfile && IsRegistering && !IsWaitingForBrowser;

    public bool ShowPasswordRequirements => ShowRegisterStep && !String.IsNullOrWhiteSpace(PasswordRequirements);

    /// <summary>The form needs room for the server list or the register form's two columns.</summary>
    public bool IsWideForm => ShowUsernameStep || ShowRegisterStep;

    public string ProviderOnlyText => Localize(Strings.Authentication.Profiles.NoUsernameNeeded,
        CurrentServerName, String.Join(", ", AuthenticationProviders.Select(p => p.Name)));

    /// <summary>"Change" beside the server, back to the username step.</summary>
    public bool ShowChange => IsAddingProfile && IsIdentityKnown;

    public bool ShowWaiting => IsWaitingForBrowser;

    public string WaitingTitle => Localize(Strings.Authentication.Profiles.Waiting, WaitingProvider?.Name ?? string.Empty);

    private bool CanChooseMethod => IsIdentityKnown && !IsWaitingForBrowser && !IsServerOffline
                                    && SelectedProfile is not { HasStoredSession: true };

    /// <summary>The account signs in with a provider: one button per linked provider.</summary>
    public bool ShowProviderStep => CanChooseMethod && MethodProviders.Count > 0 && !(UsePasswordInstead && AllowPassword);

    public bool ShowUsePasswordInstead => ShowProviderStep && AllowPassword;

    /// <summary>The account signs in with a password, or its owner chose to.</summary>
    public bool ShowProfilePassword => CanChooseMethod && AllowPassword && !ShowProviderStep;

    /// <summary>A saved profile that stayed signed in: it goes straight back in.</summary>
    public bool ShowContinue => SelectedProfile is { HasStoredSession: true } && !IsServerOffline && !IsWaitingForBrowser;

    /// <summary>The profile's server can't be reached, but the games installed here still open.</summary>
    public bool ShowPlayOffline => SelectedProfile != null && IsServerOffline && !IsWaitingForBrowser;

    /// <summary>An error that isn't about the password, which shows under its field instead.</summary>
    public bool ShowFormError => HasError && !ShowProfilePassword;

    public bool ShowPasswordError => HasError && ShowProfilePassword;

    public event EventHandler? LoginSucceeded;

    /// <summary>The chosen profile is active with its stored session; open installed games only.</summary>
    public event EventHandler? PlayOfflineRequested;

    public LoginViewModel(
        IConnectionClient connectionClient,
        AuthenticationService authenticationService,
        AuthenticationClient authenticationClient,
        SettingsProvider<Settings.Settings> settingsProvider,
        BeaconClient? beaconClient = null)
    {
        _connectionClient = connectionClient;
        _authenticationService = authenticationService;
        _authenticationClient = authenticationClient;
        _settingsProvider = settingsProvider;
        _beaconClient = beaconClient;

        if (_beaconClient != null)
            _beaconClient.OnBeaconResponse += OnBeaconResponse;

        AuthenticationProviders.CollectionChanged += (_, _) => RefreshForm();
        MethodProviders.CollectionChanged += (_, _) => RefreshForm();
        Profiles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasProfiles));

        ServerAddress = _connectionClient.GetServerAddress()?.ToString() ?? string.Empty;

        LoadProfiles();
    }

    private static readonly string[] FormProperties =
    [
        nameof(IsAddingProfile), nameof(CurrentServerName), nameof(CurrentServerHost), nameof(ShowServerHost),
        nameof(SignInToServerLabel), nameof(NewToServerLabel), nameof(IdentityTitle),
        nameof(IsIdentityKnown), nameof(ShowAddTitle), nameof(ShowUsernameStep), nameof(IsProviderOnlyServer),
        nameof(ShowUsernameField), nameof(ShowProviderOnly), nameof(ShowRegisterLink), nameof(ShowRegisterStep),
        nameof(ShowPasswordRequirements), nameof(IsWideForm), nameof(ProviderOnlyText), nameof(ShowChange),
        nameof(ShowWaiting), nameof(WaitingTitle), nameof(ShowProviderStep), nameof(ShowUsePasswordInstead),
        nameof(ShowProfilePassword), nameof(ShowContinue), nameof(ShowPlayOffline), nameof(DisplayServerHost),
        nameof(ShowFormError), nameof(ShowPasswordError),
    ];

    /// <summary>Which part of the form shows depends on most of the state, so it all updates together.</summary>
    private void RefreshForm()
    {
        foreach (var property in FormProperties)
            OnPropertyChanged(property);
    }

    partial void OnUsernameChanged(string value) => OnPropertyChanged(nameof(IdentityTitle));
    partial void OnIsRegisteringChanged(bool value) => RefreshForm();
    partial void OnIsChoosingMethodChanged(bool value) => RefreshForm();
    partial void OnPasswordRequirementsChanged(string value) => RefreshForm();
    partial void OnAllowRegistrationChanged(bool value) => RefreshForm();
    partial void OnAllowPasswordChanged(bool value) => RefreshForm();
    partial void OnHasErrorChanged(bool value) => RefreshForm();
    partial void OnIsServerOfflineChanged(bool value) => RefreshForm();
    partial void OnSelectedProfileChanged(LoginProfileViewModel? value) => RefreshForm();
    partial void OnSelectedServerChanged(LoginServerOption? value) => RefreshForm();
    partial void OnIsOtherServerSelectedChanged(bool value) => RefreshForm();
    partial void OnUsePasswordInsteadChanged(bool value) => RefreshForm();
    partial void OnIsWaitingForBrowserChanged(bool value) => RefreshForm();
    partial void OnWaitingProviderChanged(AuthenticationProvider? value) => RefreshForm();

    /// <summary>
    /// Fills the list from the profiles saved on this device and chooses the one used last, or the
    /// add-profile form when there are none.
    /// </summary>
    public void LoadProfiles()
    {
        var profiles = _authenticationService.GetProfiles();
        var activeId = _settingsProvider.CurrentValue.Authentication.ActiveProfileId;
        var lastUsed = profiles.FirstOrDefault(p => p.Id == activeId) ?? profiles.FirstOrDefault();

        foreach (var profile in Profiles)
            profile.PropertyChanged -= OnProfileChanged;

        Profiles.Clear();

        foreach (var profile in profiles)
        {
            var item = new LoginProfileViewModel(profile, profile.Id == lastUsed?.Id);

            item.PropertyChanged += OnProfileChanged;
            Profiles.Add(item);
        }

        LoadServers();

        var selected = Profiles.FirstOrDefault(p => p.IsLastUsed);

        if (selected != null)
            ShowProfile(selected);
        else
            ShowAddProfile();
    }

    private void LoadServers()
    {
        var current = SelectedServer?.Address;

        Servers.Clear();

        foreach (var profile in _authenticationService.GetProfiles())
            AddServer(profile.ServerName, profile.ServerAddress);

        // A server signed out of before profiles existed, or chosen before this screen opened
        AddServer(null, _connectionClient.GetServerAddress() ?? _settingsProvider.CurrentValue.Authentication.ServerAddress);

        SelectServerOption(Servers.FirstOrDefault(s => s.Address == current) ?? Servers.FirstOrDefault());
    }

    private void AddServer(string? name, Uri? address)
    {
        if (address == null || Servers.Any(s => s.Address == address.ToString()))
            return;

        Servers.Add(new LoginServerOption(name, address));
    }

    private void OnProfileChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender != SelectedProfile)
            return;

        if (e.PropertyName is nameof(LoginProfileViewModel.HasStoredSession) or nameof(LoginProfileViewModel.ServerStatus))
        {
            IsServerOffline = SelectedProfile.IsUnreachable;
            RefreshForm();
        }
    }

    /// <summary>Points the form at a saved profile. Changes nothing outside this screen.</summary>
    public void ShowProfile(LoginProfileViewModel profile)
    {
        CancelProviderWait();

        foreach (var item in Profiles)
            item.IsSelected = item == profile;

        SelectedProfile = profile;
        Username = profile.UserName;
        ServerAddress = profile.ServerAddress?.ToString() ?? string.Empty;
        IsServerOffline = profile.IsUnreachable;
        ResetForm();
        SetMethod(profile.SignInProviders);
    }

    /// <summary>Points the form at adding a profile.</summary>
    public void ShowAddProfile()
    {
        CancelProviderWait();

        foreach (var item in Profiles)
            item.IsSelected = false;

        SelectedProfile = null;
        Username = string.Empty;
        IsServerOffline = false;
        ServerAddress = SelectedServer?.Address ?? OtherServerAddress;
        ResetForm();
        SetMethod([]);
    }

    private void ResetForm()
    {
        Password = string.Empty;
        PasswordConfirmation = string.Empty;
        IsPasswordRevealed = false;
        IsRegistering = false;
        IsChoosingMethod = false;
        UsePasswordInstead = false;
        HasError = false;
        StatusMessage = string.Empty;
    }

    /// <summary>Remembers how the account signs in; the buttons follow once the server's providers are known.</summary>
    private void SetMethod(IEnumerable<string> providerSlugs)
    {
        _methodSlugs = providerSlugs.ToList();
        ApplyMethod();
    }

    private void ApplyMethod()
    {
        var linked = AuthenticationProviders
            .Where(p => _methodSlugs.Contains(p.Slug, StringComparer.OrdinalIgnoreCase))
            .ToList();

        // No password to fall back on: offer whatever the server has
        if (linked.Count == 0 && !AllowPassword)
            linked = AuthenticationProviders.ToList();

        if (linked.SequenceEqual(MethodProviders))
            return;

        MethodProviders.Clear();

        foreach (var provider in linked)
            MethodProviders.Add(provider);
    }

    private void SelectServerOption(LoginServerOption? server)
    {
        foreach (var item in Servers)
            item.IsSelected = item == server;

        SelectedServer = server;
        IsOtherServerSelected = server == null;

        if (IsAddingProfile)
            ServerAddress = server?.Address ?? OtherServerAddress;
    }

    [RelayCommand]
    private Task SelectProfileAsync(LoginProfileViewModel profile)
    {
        ShowProfile(profile);

        return PrepareServerAsync(profile.ServerAddress.ToString(), profile);
    }

    [RelayCommand]
    private Task AddProfileAsync()
    {
        ShowAddProfile();

        if (DiscoverServers)
            _ = ScanAsync();

        return String.IsNullOrWhiteSpace(ServerAddress) ? Task.CompletedTask : PrepareServerAsync(ServerAddress, null);
    }

    [RelayCommand]
    private Task SelectServerAsync(LoginServerOption server)
    {
        SelectServerOption(server);
        HasError = false;

        return PrepareServerAsync(server.Address, null);
    }

    [RelayCommand]
    private void SelectOtherServer()
    {
        SelectServerOption(null);
        HasError = false;
    }

    partial void OnOtherServerAddressChanged(string value)
    {
        if (IsAddingProfile && IsOtherServerSelected)
            ServerAddress = value;

        RefreshForm();
    }

    [RelayCommand]
    private void TogglePasswordReveal() => IsPasswordRevealed = !IsPasswordRevealed;

    /// <summary>
    /// Checks whether every saved profile's server answers, for the note on each row.
    /// </summary>
    public async Task CheckProfileServersAsync()
    {
        await Task.WhenAll(Profiles.ToList().Select(async profile =>
        {
            var online = await PingAsync(profile.ServerAddress);

            await Dispatcher.UIThread.InvokeAsync(() =>
                profile.ServerStatus = online ? ProfileServerStatus.Online : ProfileServerStatus.Unreachable);
        }));
    }

    private async Task<bool> PingAsync(Uri address)
    {
        try
        {
            return await _connectionClient.PingAsync(address);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Connects to the chosen server, if it answers, so the form shows what it allows: providers,
    /// registration, a password at all.
    /// </summary>
    private async Task PrepareServerAsync(string address, LoginProfileViewModel? profile)
    {
        var preparation = Interlocked.Increment(ref _serverPreparation);

        try
        {
            await _connectionClient.UpdateServerAddressAsync(address);

            if (preparation != _serverPreparation)
                return;

            if (profile != null)
                profile.ServerStatus = ProfileServerStatus.Online;

            IsServerOffline = false;
            await LoadAuthenticationProvidersAsync();
        }
        catch (Exception)
        {
            if (preparation != _serverPreparation)
                return;

            AuthenticationProviders.Clear();
            ApplyMethod();

            if (profile != null)
            {
                profile.ServerStatus = ProfileServerStatus.Unreachable;
                IsServerOffline = true;
            }
        }
    }

    /// <summary>Connects to the server the add-profile form points at, for what it allows.</summary>
    public Task PrepareChosenServerAsync() => PrepareServerAsync(ServerAddress, null);

    public async Task LoadAuthenticationProvidersAsync()
    {
        try
        {
            var providers = await _authenticationClient.GetAuthenticationProvidersAsync();

            // Clear after the await so overlapping calls replace rather than append
            AuthenticationProviders.Clear();

            if (providers != null)
            {
                foreach (var provider in providers)
                    AuthenticationProviders.Add(provider);
            }
        }
        catch
        {
            // External providers unavailable - username/password login still works
            AuthenticationProviders.Clear();
        }

        AllowPassword = await _authenticationClient.GetPasswordAllowedAsync();

        AllowRegistration = await _authenticationClient.GetRegistrationAllowedAsync();

        if ((!AllowRegistration || !AllowPassword) && IsRegistering)
            IsRegistering = false;

        if (AllowRegistration)
            PasswordRequirements = (await _authenticationClient.GetPasswordPolicyAsync())?.Describe() ?? string.Empty;

        AutoRedirectToProvider = await _authenticationClient.GetAutoRedirectToProviderAsync();

        ApplyMethod();
    }

    /// <summary>
    /// The server sends everyone to its one provider: go straight to waiting on the browser,
    /// unless the profile can sign in without it.
    /// </summary>
    public async Task TryAutoRedirectToProviderAsync()
    {
        if (IsServerOffline || !AutoRedirectToProvider || IsLoading || IsWaitingForBrowser || ShowContinue)
            return;

        // Mirror server behavior: only auto-challenge when exactly one provider exists.
        if (AuthenticationProviders.Count == 1)
            await LoginWithProviderAsync(AuthenticationProviders[0]);
    }

    /// <summary>
    /// Connects to the server the form points at: the chosen profile's, or the one picked or typed
    /// in the add-profile form. Reports and returns null when it can't.
    /// </summary>
    private async Task<Uri?> ConnectToChosenServerAsync()
    {
        var address = SelectedProfile?.ServerAddress.ToString() ?? ServerAddress;

        if (String.IsNullOrWhiteSpace(address))
        {
            StatusMessage = Localize(Strings.Authentication.Server.Address.Missing);
            HasError = true;
            return null;
        }

        try
        {
            await _connectionClient.UpdateServerAddressAsync(address);
        }
        catch (Exception ex)
        {
            StatusMessage = Localize(Strings.Authentication.Server.ConnectionFailed, ex.Message);
            HasError = true;
            return null;
        }

        var serverAddress = _connectionClient.GetServerAddress();

        if (serverAddress == null)
        {
            StatusMessage = Localize(Strings.Authentication.Login.NoServerConfigured);
            HasError = true;
        }

        return serverAddress;
    }

    /// <summary>Remembers what the form chose about the profile that just signed in, and how it signed in.</summary>
    private void RememberProfileChoices(string? providerSlug)
    {
        var serverName = IsAddingProfile && !IsOtherServerSelected ? SelectedServer?.Name : null;
        var serverHost = LoginProfileViewModel.HostOf(_connectionClient.GetServerAddress());

        _authenticationService.UpdateActiveProfile(profile =>
        {
            profile.StaySignedIn = StaySignedIn;
            profile.SignInProviders = String.IsNullOrEmpty(providerSlug) ? new() : new() { providerSlug };

            // A name that's only the host adds nothing; the profile falls back to the host anyway
            if (!String.IsNullOrWhiteSpace(serverName) && serverName != serverHost)
                profile.ServerName = serverName;
        });
    }

    /// <summary>
    /// The username step's Continue: asks the server how the account signs in, then asks for that.
    /// An account the server doesn't know is asked for a password, so the answer gives nothing away.
    /// </summary>
    [RelayCommand]
    private async Task ChooseMethodAsync()
    {
        if (String.IsNullOrWhiteSpace(Username))
        {
            StatusMessage = Localize(Strings.Authentication.Profiles.MissingUsername);
            HasError = true;
            return;
        }

        IsLoading = true;
        HasError = false;
        StatusMessage = string.Empty;

        try
        {
            if (await ConnectToChosenServerAsync() == null)
                return;

            await LoadAuthenticationProvidersAsync();

            var method = await _authenticationClient.GetSignInMethodAsync(Username.Trim());

            Password = string.Empty;
            UsePasswordInstead = false;
            SetMethod(method.Providers);
            IsChoosingMethod = true;
        }
        catch (Exception ex)
        {
            StatusMessage = Localize(Strings.Authentication.Server.ConnectionFailed, ex.Message);
            HasError = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Back from the method step to the server and username.</summary>
    [RelayCommand]
    private void ChangeIdentity()
    {
        CancelProviderWait();
        IsChoosingMethod = false;
        UsePasswordInstead = false;
        Password = string.Empty;
        HasError = false;
        StatusMessage = string.Empty;
        SetMethod([]);
    }

    [RelayCommand]
    private void UsePassword()
    {
        UsePasswordInstead = true;
        HasError = false;
        StatusMessage = string.Empty;
    }

    [RelayCommand]
    private async Task LoginAsync()
    {
        if (IsServerOffline)
        {
            StatusMessage = Localize(Strings.Authentication.Login.ServerOffline);
            HasError = true;
            return;
        }

        if (!AllowPassword)
        {
            StatusMessage = Localize(Strings.Authentication.Login.PasswordDisabled);
            HasError = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            StatusMessage = Localize(Strings.Authentication.Login.MissingCredentials);
            HasError = true;
            return;
        }

        IsLoading = true;
        HasError = false;
        StatusMessage = Localize(Strings.Authentication.Login.LoggingIn);

        try
        {
            var serverAddress = await ConnectToChosenServerAsync();

            if (serverAddress == null)
                return;

            await _authenticationService.Login(serverAddress, Username.Trim(), Password);

            RememberProfileChoices(null);

            StatusMessage = Localize(Strings.Authentication.Login.Succeeded);
            LoginSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (AuthFailedException ex)
        {
            Password = string.Empty;
            StatusMessage = FormatError(ex.ErrorData, Localize(Strings.Authentication.Profiles.WrongPassword, CurrentServerName));
            HasError = true;
        }
        catch (Exception ex)
        {
            StatusMessage = Localize(Strings.Authentication.Login.Failed, ex.Message);
            HasError = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Signs a profile that stayed signed in back in with its stored session.</summary>
    [RelayCommand]
    private async Task ContinueAsync()
    {
        if (SelectedProfile == null)
            return;

        IsLoading = true;
        HasError = false;
        StatusMessage = Localize(Strings.Authentication.Login.LoggingIn);

        try
        {
            await _authenticationService.Login(SelectedProfile.Id);

            StatusMessage = Localize(Strings.Authentication.Login.Succeeded);
            LoginSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // An expired session is gone for good; what's left is the password.
            SelectedProfile.HasStoredSession = _authenticationService.GetProfiles()
                .Any(p => p.Id == SelectedProfile.Id && p.Token != null);

            StatusMessage = ex is AuthFailedException auth
                ? FormatError(auth.ErrorData, auth.Message)
                : Localize(Strings.Authentication.Login.Failed, ex.Message);
            HasError = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Drops the chosen profile's stored session, so it asks for a password.</summary>
    [RelayCommand]
    private async Task ForgetSessionAsync()
    {
        if (SelectedProfile == null)
            return;

        await _authenticationService.ForgetSessionAsync(SelectedProfile.Id);

        SelectedProfile.HasStoredSession = false;
        ResetForm();
    }

    /// <summary>
    /// Opens the games installed here while the profile's server is unreachable. A signed-out
    /// profile can too; it just can't reach anything that needs the server.
    /// </summary>
    [RelayCommand]
    private void PlayOffline()
    {
        if (SelectedProfile == null)
            return;

        try
        {
            _authenticationService.ActivateStoredProfile(SelectedProfile.Id);

            PlayOfflineRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            StatusMessage = Localize(Strings.Authentication.Login.Failed, ex.Message);
            HasError = true;
        }
    }

    /// <summary>Checks the unreachable profile's server again.</summary>
    [RelayCommand]
    private async Task TryAgainAsync()
    {
        if (SelectedProfile == null)
            return;

        IsLoading = true;
        HasError = false;
        StatusMessage = string.Empty;

        try
        {
            await PrepareServerAsync(SelectedProfile.ServerAddress.ToString(), SelectedProfile);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task RegisterAsync()
    {
        if (IsServerOffline)
        {
            StatusMessage = Localize(Strings.Authentication.Login.ServerOffline);
            HasError = true;
            return;
        }

        if (!AllowPassword)
        {
            StatusMessage = Localize(Strings.Authentication.Login.PasswordDisabled);
            HasError = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            StatusMessage = Localize(Strings.Authentication.Login.MissingCredentials);
            HasError = true;
            return;
        }

        if (Password != PasswordConfirmation)
        {
            StatusMessage = Localize(Strings.Authentication.Register.PasswordsDoNotMatch);
            HasError = true;
            return;
        }

        IsLoading = true;
        HasError = false;
        StatusMessage = Localize(Strings.Authentication.Register.Registering);

        try
        {
            if (await ConnectToChosenServerAsync() == null)
                return;

            await _authenticationService.Register(Username.Trim(), Password, PasswordConfirmation);

            RememberProfileChoices(null);

            StatusMessage = Localize(Strings.Authentication.Register.Succeeded);
            LoginSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (RegisterFailedException ex)
        {
            StatusMessage = FormatError(ex.ErrorData, ex.Message);
            HasError = true;
        }
        catch (Exception ex)
        {
            StatusMessage = Localize(Strings.Authentication.Register.Failed, ex.Message);
            HasError = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Between the username step and registering a new account.</summary>
    [RelayCommand]
    private void ToggleMode()
    {
        IsRegistering = !IsRegistering;
        IsChoosingMethod = false;
        HasError = false;
        StatusMessage = string.Empty;
        Password = string.Empty;
        PasswordConfirmation = string.Empty;
    }

    /// <summary>
    /// Prefer the server's per-error detail (password complexity rules, username availability, ...)
    /// over the SDK's generic exception message.
    /// </summary>
    private static string FormatError(ErrorResponse? errorData, string fallback)
    {
        var details = errorData?.DetailsMessages?
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .ToArray();

        if (details?.Length > 0)
            return string.Join(Environment.NewLine, details);

        if (!string.IsNullOrWhiteSpace(errorData?.Message))
            return errorData.Message;

        return fallback;
    }

    /// <summary>
    /// Opens the provider's sign-in page in the browser and waits, up to five minutes, for the
    /// server to hand over the session it creates.
    /// </summary>
    [RelayCommand]
    private async Task LoginWithProviderAsync(AuthenticationProvider provider)
    {
        if (IsServerOffline)
        {
            StatusMessage = Localize(Strings.Authentication.Login.ServerOffline);
            HasError = true;
            return;
        }

        HasError = false;
        StatusMessage = string.Empty;

        var serverAddress = await ConnectToChosenServerAsync();

        if (serverAddress == null)
            return;

        var attempt = ++_providerAttempt;
        var requestId = Guid.NewGuid().ToString();

        try
        {
            _browserUrl = _authenticationClient.GetAuthenticationProviderLoginUrl(provider.Slug, requestId);
            WaitingProvider = provider;
            IsWaitingForBrowser = true;

            OpenBrowser(_browserUrl);

            var token = await PollForTokenAsync(requestId, ProviderSignInTimeout);

            // Cancelled, or replaced by another sign-in: whoever did that owns the form now
            if (attempt != _providerAttempt)
                return;

            IsWaitingForBrowser = false;

            if (token == null)
            {
                StatusMessage = Localize(Strings.Authentication.Login.TimedOut);
                HasError = true;
                return;
            }

            IsLoading = true;
            StatusMessage = Localize(Strings.Authentication.Login.LoggingIn);

            await _authenticationService.Login(serverAddress, token);
            RememberProfileChoices(provider.Slug);
            StatusMessage = Localize(Strings.Authentication.Login.Succeeded);
            LoginSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            if (attempt != _providerAttempt)
                return;

            StatusMessage = Localize(Strings.Authentication.Login.Failed, ex.Message);
            HasError = true;
        }
        finally
        {
            if (attempt == _providerAttempt)
            {
                IsWaitingForBrowser = false;
                IsLoading = false;
            }
        }
    }

    [RelayCommand]
    private void OpenBrowserAgain()
    {
        if (_browserUrl != null)
            OpenBrowser(_browserUrl);
    }

    internal TimeSpan ProviderSignInTimeout { get; set; } = TimeSpan.FromMinutes(5);
    internal TimeSpan ProviderPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Stops waiting for a provider sign-in, quietly: the user moved on (changed server, signed out, the
    /// screen was reset), so there's nothing to report.
    /// </summary>
    [RelayCommand]
    public void CancelProviderSignIn()
    {
        if (!IsWaitingForBrowser)
            return;

        CancelProviderWait();
        IsLoading = false;
        HasError = false;
        StatusMessage = string.Empty;
    }

    /// <summary>
    /// Clears what the last sign-in left on the form (password, the success message, register mode, the
    /// offline flag) so the screen reads fresh after a sign-out or an expired session.
    /// </summary>
    public void ResetForSignIn(string? statusMessage = null, bool isError = false)
    {
        CancelProviderSignIn();

        Password = string.Empty;
        PasswordConfirmation = string.Empty;
        IsRegistering = false;
        IsServerOffline = false;
        ServerAddress = _connectionClient.GetServerAddress()?.ToString() ?? string.Empty;
        StatusMessage = statusMessage ?? string.Empty;
        HasError = isError;
    }

    /// <summary>Stops waiting on the browser; the request on the server simply expires.</summary>
    private void CancelProviderWait()
    {
        _providerAttempt++;
        _pollCts?.Cancel();
        IsWaitingForBrowser = false;
    }

    private async Task<AuthToken?> PollForTokenAsync(string requestId, TimeSpan timeout)
    {
        _pollCts?.Cancel();
        _pollCts = new CancellationTokenSource(timeout);

        var cancellation = _pollCts.Token;

        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var token = await _authenticationClient.RedeemTokenAsync(requestId);

                if (token != null)
                    return token;

                await Task.Delay(ProviderPollInterval, cancellation);
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout or cancellation
        }

        return null;
    }

    /// <summary>Opens the provider's sign-in page; tests replace it so no browser starts.</summary>
    internal Action<Uri> OpenBrowser { get; set; } = OpenSystemBrowser;

    private static void OpenSystemBrowser(Uri url)
    {
        var urlString = url.ToString();

        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                Process.Start(new ProcessStartInfo(urlString) { UseShellExecute = true });
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                Process.Start("xdg-open", urlString);
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                Process.Start("open", urlString);
        }
        catch (Exception)
        {
            // No browser to open; "Open the browser again" is there to retry
        }
    }

    /// <summary>Looks for servers on the network to offer in the add-profile form.</summary>
    public async Task ScanAsync()
    {
        if (_beaconClient == null || _discoveryToken != null)
            return;

        try
        {
            _discoveryToken = new CancellationTokenSource();

            await _beaconClient.StartProbeAsync(cancellationToken: _discoveryToken.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected when cancelled
        }
        finally
        {
            _beaconClient.CleanupProbe();
            _discoveryToken?.Dispose();
            _discoveryToken = null;
        }
    }

    private void OnBeaconResponse(object sender, BeaconResponseArgs e)
    {
        var discovered = new DiscoveredServer(e.Message, e.EndPoint);

        Dispatcher.UIThread.Post(() =>
        {
            var hadServer = Servers.Count > 0;

            AddServer(discovered.Name, discovered.Address);

            // Nothing was on offer, so the form was waiting on a typed address; offer the find instead
            if (!hadServer && IsAddingProfile && IsOtherServerSelected && String.IsNullOrWhiteSpace(OtherServerAddress))
            {
                SelectServerOption(Servers.FirstOrDefault());

                if (SelectedServer != null)
                    _ = PrepareServerAsync(SelectedServer.Address, null);
            }
        });
    }

    public void Dispose()
    {
        if (_beaconClient != null)
            _beaconClient.OnBeaconResponse -= OnBeaconResponse;

        _discoveryToken?.Cancel();
        _pollCts?.Cancel();
    }
}
