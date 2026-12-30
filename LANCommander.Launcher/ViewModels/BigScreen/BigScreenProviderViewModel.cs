using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using AuthenticationProvider = LANCommander.SDK.Models.AuthenticationProvider;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>
/// An account that signs in with a provider, such as Discord: A opens the provider's page in the
/// browser on this device and waits for it, as the desktop does. A server without passwords comes here
/// straight from choosing it, with no username.
/// </summary>
public partial class BigScreenProviderViewModel : BigScreenPageViewModel
{
    private readonly BigScreenSignInViewModel _signIn;

    public BigScreenProviderViewModel(BigScreenShellViewModel shell, BigScreenSignInViewModel signIn) : base(shell)
    {
        _signIn = signIn;

        UpdateHints();
    }

    public LoginViewModel Login => _signIn.Login;

    /// <summary>The provider A opens: the account's first linked one, or the server's only one.</summary>
    public AuthenticationProvider? Provider => Login.ShowProviderOnly || !Login.IsIdentityKnown
        ? Login.AuthenticationProviders.FirstOrDefault()
        : Login.MethodProviders.FirstOrDefault();

    public string Title => Login.IsIdentityKnown
        ? Login.IdentityTitle
        : Localize(Strings.Authentication.Profiles.Add);

    public string Description => Login.IsIdentityKnown
        ? Localize(Strings.BigScreen.SignIn.SignsInWith, Provider?.Name ?? string.Empty)
        : Login.ProviderOnlyText;

    public string WaitingText => Localize(Strings.BigScreen.SignIn.FinishInBrowser, Provider?.Name ?? string.Empty);

    public string SignInLabel => Localize(Strings.Authentication.Login.SignInWithProvider, Provider?.Name ?? string.Empty);

    /// <summary>Y: the account has a password too, and the server still takes them.</summary>
    public bool CanUsePassword => Login.IsIdentityKnown && Login.AllowPassword;

    [RelayCommand]
    private void OpenBrowser()
    {
        if (Login.IsWaitingForBrowser)
            Login.OpenBrowserAgainCommand.Execute(null);
        else if (Provider != null)
            // Waits up to five minutes for the browser; the page shows the wait meanwhile
            _ = Login.LoginWithProviderCommand.ExecuteAsync(Provider);
    }

    [RelayCommand]
    private void UsePassword()
    {
        Login.CancelProviderSignInCommand.Execute(null);
        Login.UsePasswordCommand.Execute(null);
        Shell.NavigateTo(new BigScreenPasswordViewModel(Shell, _signIn));
    }

    public override void OnShown()
    {
        Login.PropertyChanged += OnLoginPropertyChanged;
        Refresh();
    }

    public override void OnHidden()
    {
        Login.PropertyChanged -= OnLoginPropertyChanged;

        // Nobody's looking at the wait any more, so stop it rather than sign in out of sight
        if (Login.IsWaitingForBrowser)
            Login.CancelProviderSignInCommand.Execute(null);
    }

    private void OnLoginPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LoginViewModel.IsWaitingForBrowser) or nameof(LoginViewModel.ShowProviderStep)
            or nameof(LoginViewModel.HasError) or nameof(LoginViewModel.IsLoading))
            Refresh();
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(Provider));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(WaitingText));
        OnPropertyChanged(nameof(SignInLabel));
        OnPropertyChanged(nameof(CanUsePassword));
        UpdateHints();
    }

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>();

        if (!Login.IsLoading)
            hints.Add(new ButtonHint(GamepadButton.South, Localize(Login.IsWaitingForBrowser
                ? Strings.Authentication.Profiles.OpenBrowserAgain
                : Strings.BigScreen.SignIn.OpenBrowserHere), OpenBrowserCommand));

        if (CanUsePassword)
            hints.Add(new ButtonHint(GamepadButton.North, Localize(Strings.BigScreen.SignIn.UsePassword), UsePasswordCommand));

        hints.Add(BackHint());

        Hints.ReplaceWith(hints);
    }
}
