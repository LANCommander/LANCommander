using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using AuthenticationProvider = LANCommander.SDK.Models.AuthenticationProvider;
using ErrorResponse = LANCommander.SDK.Models.ErrorResponse;

namespace LANCommander.Launcher.ViewModels;

public partial class LoginViewModel : ViewModelBase
{
    private readonly IConnectionClient _connectionClient;
    private readonly AuthenticationService _authenticationService;
    private readonly AuthenticationClient _authenticationClient;
    private readonly SettingsProvider<Settings.Settings> _settingsProvider;

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private string _passwordConfirmation = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPasswordConfirmation))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordRequirements))]
    private bool _isRegistering;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPasswordRequirements))]
    private string _passwordRequirements = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRegisterToggle))]
    private bool _allowRegistration = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCredentialFields))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordConfirmation))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordRequirements))]
    [NotifyPropertyChangedFor(nameof(ShowPrimaryButtons))]
    [NotifyPropertyChangedFor(nameof(ShowRegisterToggle))]
    [NotifyPropertyChangedFor(nameof(ShowProviderSeparator))]
    private bool _allowPassword = true;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPrimaryButtons))]
    [NotifyPropertyChangedFor(nameof(ShowProviderButtons))]
    [NotifyPropertyChangedFor(nameof(ShowProviderSeparator))]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _serverAddress = string.Empty;

    [ObservableProperty]
    private bool _isServerOffline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCredentialFields))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordConfirmation))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordRequirements))]
    [NotifyPropertyChangedFor(nameof(ShowPrimaryButtons))]
    [NotifyPropertyChangedFor(nameof(ShowRegisterToggle))]
    [NotifyPropertyChangedFor(nameof(ShowProviderButtons))]
    [NotifyPropertyChangedFor(nameof(ShowProviderSeparator))]
    private bool _autoRedirectToProvider;

    public ObservableCollection<AuthenticationProvider> AuthenticationProviders { get; } = new();

    // When auto-redirect is enabled, or the server disables password auth, the username/password login path is hidden entirely.
    public bool ShowCredentialFields => !AutoRedirectToProvider && AllowPassword;

    public bool ShowPasswordConfirmation => IsRegistering && !AutoRedirectToProvider && AllowPassword;

    public bool ShowPasswordRequirements => ShowPasswordConfirmation && !string.IsNullOrWhiteSpace(PasswordRequirements);

    public bool ShowPrimaryButtons => !IsLoading && !AutoRedirectToProvider && AllowPassword;

    public bool ShowRegisterToggle => AllowRegistration && !AutoRedirectToProvider && AllowPassword;

    public bool ShowProviderButtons => !IsLoading && (AutoRedirectToProvider
        ? AuthenticationProviders.Count > 1
        : AuthenticationProviders.Count >= 1);

    // The "or" separator only makes sense when both credential fields and provider buttons are shown.
    public bool ShowProviderSeparator => !AutoRedirectToProvider && AllowPassword && ShowProviderButtons;

    public event EventHandler? LoginSucceeded;
    public event EventHandler? ChangeServerRequested;

    public LoginViewModel(
        IConnectionClient connectionClient,
        AuthenticationService authenticationService,
        AuthenticationClient authenticationClient,
        SettingsProvider<Settings.Settings> settingsProvider)
    {
        _connectionClient = connectionClient;
        _authenticationService = authenticationService;
        _authenticationClient = authenticationClient;
        _settingsProvider = settingsProvider;

        AuthenticationProviders.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ShowProviderButtons));
            OnPropertyChanged(nameof(ShowProviderSeparator));
        };

        ServerAddress = _connectionClient.GetServerAddress()?.ToString() ?? "Not connected";
    }

    /// <summary>
    /// Clears what the last sign-in left on the form (password, "Login successful!", register mode, offline flag) so
    /// the screen reads fresh after a sign-out or an expired session. The username is kept for convenience.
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
    }

    public async Task TryAutoRedirectToProviderAsync()
    {
        if (IsServerOffline || !AutoRedirectToProvider || IsLoading)
            return;

        // Mirror server behavior: only auto-challenge when exactly one provider exists.
        if (AuthenticationProviders.Count == 1)
            await LoginWithProviderAsync(AuthenticationProviders[0]);
    }

    [RelayCommand]
    private async Task LoginAsync()
    {
        if (IsServerOffline)
        {
            StatusMessage = "Server is offline. Please try again later or change server.";
            HasError = true;
            return;
        }

        if (!AllowPassword)
        {
            StatusMessage = "Password authentication is disabled. Please sign in with an external provider.";
            HasError = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            StatusMessage = "Please enter username and password";
            HasError = true;
            return;
        }

        IsLoading = true;
        HasError = false;
        StatusMessage = "Logging in...";

        try
        {
            var serverAddress = _connectionClient.GetServerAddress();
            
            if (serverAddress == null)
            {
                StatusMessage = "No server configured";
                HasError = true;
                return;
            }

            await _authenticationService.Login(serverAddress, Username, Password);

            StatusMessage = "Login successful!";
            LoginSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (AuthFailedException ex)
        {
            StatusMessage = FormatError(ex.ErrorData, $"Login failed: {ex.Message}");
            HasError = true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Login failed: {ex.Message}";
            HasError = true;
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
            StatusMessage = "Server is offline. Please try again later or change server.";
            HasError = true;
            return;
        }

        if (!AllowPassword)
        {
            StatusMessage = "Password authentication is disabled. Please sign in with an external provider.";
            HasError = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            StatusMessage = "Please enter username and password";
            HasError = true;
            return;
        }

        if (Password != PasswordConfirmation)
        {
            StatusMessage = "Passwords do not match";
            HasError = true;
            return;
        }

        IsLoading = true;
        HasError = false;
        StatusMessage = "Registering...";

        try
        {
            await _authenticationService.Register(Username, Password, PasswordConfirmation);

            StatusMessage = "Registration successful!";
            LoginSucceeded?.Invoke(this, EventArgs.Empty);
        }
        catch (RegisterFailedException ex)
        {
            StatusMessage = FormatError(ex.ErrorData, ex.Message);
            HasError = true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Registration failed: {ex.Message}";
            HasError = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void ToggleMode()
    {
        IsRegistering = !IsRegistering;
        HasError = false;
        StatusMessage = string.Empty;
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

    [RelayCommand]
    private async Task LoginWithProviderAsync(AuthenticationProvider provider)
    {
        if (IsServerOffline)
        {
            StatusMessage = "Server is offline. Please try again later or change server.";
            HasError = true;
            return;
        }

        CancelProviderSignIn();

        var attempt = new CancellationTokenSource();
        _providerSignIn = attempt;

        IsLoading = true;
        HasError = false;
        StatusMessage = $"Signing in with {provider.Name}...";

        try
        {
            var serverAddress = _connectionClient.GetServerAddress();
            if (serverAddress == null)
            {
                StatusMessage = "No server configured";
                HasError = true;
                return;
            }

            var requestId = Guid.NewGuid().ToString();
            var loginUrl = _authenticationClient.GetAuthenticationProviderLoginUrl(provider.Slug, requestId);

            OpenBrowser(loginUrl);

            var token = await PollForTokenAsync(requestId, ProviderSignInTimeout, attempt.Token);

            attempt.Token.ThrowIfCancellationRequested();

            if (token != null)
            {
                await _authenticationService.Login(serverAddress, token);
                StatusMessage = "Login successful!";
                LoginSucceeded?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                StatusMessage = $"Signing in with {provider.Name} timed out. Please try again.";
                HasError = true;
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            // Changed server, signed out, or started another sign-in: whoever cancelled owns the screen now
        }
        catch (Exception ex)
        {
            StatusMessage = $"Login failed: {ex.Message}";
            HasError = true;
        }
        finally
        {
            if (ReferenceEquals(_providerSignIn, attempt))
            {
                _providerSignIn = null;
                IsLoading = false;
            }

            attempt.Dispose();
        }
    }

    internal TimeSpan ProviderSignInTimeout { get; set; } = TimeSpan.FromMinutes(5);
    internal TimeSpan ProviderPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The provider sign-in waiting for the browser, if any. Only touched on the UI thread.</summary>
    private CancellationTokenSource? _providerSignIn;

    /// <summary>
    /// Stops waiting for a provider sign-in, quietly: the user moved on (changed server, signed out, the session
    /// screen was reset), so there's nothing to report.
    /// </summary>
    public void CancelProviderSignIn()
    {
        if (_providerSignIn is not { } attempt)
            return;

        _providerSignIn = null;
        attempt.Cancel();

        IsLoading = false;
        HasError = false;
        StatusMessage = string.Empty;
    }

    /// <summary>The token once the browser sign-in finishes, or null when it doesn't within <paramref name="timeout"/>.</summary>
    /// <exception cref="OperationCanceledException">The sign-in was abandoned.</exception>
    private async Task<LANCommander.SDK.Models.AuthToken?> PollForTokenAsync(
        string requestId, TimeSpan timeout, CancellationToken abandoned)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            abandoned.ThrowIfCancellationRequested();

            var token = await _authenticationClient.RedeemTokenAsync(requestId);

            if (token != null)
                return token;

            await Task.Delay(ProviderPollInterval, abandoned);
        }

        return null;
    }

    /// <summary>Opens the provider's sign-in page; tests replace it so no browser starts.</summary>
    internal Action<Uri> OpenBrowser { get; set; } = OpenSystemBrowser;

    private static void OpenSystemBrowser(Uri url)
    {
        var urlString = url.ToString();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            Process.Start(new ProcessStartInfo(urlString) { UseShellExecute = true });
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            Process.Start("xdg-open", urlString);
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            Process.Start("open", urlString);
    }

    [RelayCommand]
    private void ChangeServer()
    {
        CancelProviderSignIn();
        ChangeServerRequested?.Invoke(this, EventArgs.Empty);
    }
}
