using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>
/// Signing in on a big screen: the profiles saved on this device or handheld, with the one in focus
/// described above them. Everything it does goes through the desktop's <see cref="LoginViewModel"/>,
/// so a profile signs in the same way from either; only the typing differs, on the on-screen keyboard.
/// </summary>
public partial class BigScreenSignInViewModel : BigScreenPageViewModel, IDisposable
{
    public BigScreenSignInViewModel(BigScreenShellViewModel shell, LoginViewModel login) : base(shell)
    {
        Login = login;
        Login.PropertyChanged += OnLoginPropertyChanged;
        Login.Profiles.CollectionChanged += OnProfilesChanged;

        UpdateHints();
    }

    public LoginViewModel Login { get; }

    public ObservableCollection<LoginProfileViewModel> Profiles => Login.Profiles;

    /// <summary>The profile described in the hero; the one A signs in.</summary>
    public LoginProfileViewModel? Selected => Login.SelectedProfile;

    public bool HasSelected => Selected != null;

    public string ProfilesHeading => Localize(Strings.BigScreen.SignIn.ProfilesOnDevice);

    /// <summary>What A does for the profile in focus, as the hero's button says it.</summary>
    public string? PrimaryLabel =>
        Login.ShowContinue ? Localize(Strings.Authentication.Profiles.Continue)
        : Login.ShowPlayOffline ? Localize(Strings.Authentication.Profiles.PlayOffline)
        : Login.ShowProviderStep ? Localize(Strings.Authentication.Login.SignInWithProvider, Login.MethodProviders[0].Name)
        : Login.ShowProfilePassword ? Localize(Shell.IsHandheld ? Strings.BigScreen.SignIn.EnterPassword : Strings.Authentication.Login.SignIn)
        : null;

    public bool HasPrimary => PrimaryLabel != null && !Login.IsLoading;

    /// <summary>The server didn't answer: Y checks again.</summary>
    public bool HasTryAgain => Login.ShowPlayOffline && !Login.IsLoading;

    /// <summary>The line under the hero: what still works offline, or what went wrong last time.</summary>
    public string? Message =>
        Login.HasError ? Login.StatusMessage
        : Login.ShowPlayOffline ? Localize(Login.InstalledGameCount == 1
            ? Strings.BigScreen.SignIn.OfflineGames.One
            : Strings.BigScreen.SignIn.OfflineGames.Other, Login.InstalledGameCount)
        : null;

    public bool HasMessage => !string.IsNullOrEmpty(Message);

    /// <summary>Focus landing on a profile's tile describes it, and gets its server ready.</summary>
    public void Focus(LoginProfileViewModel profile)
    {
        if (profile != Selected)
            Login.SelectProfileCommand.Execute(profile);
    }

    /// <summary>A on a profile: back in with its session, or on to its password.</summary>
    [RelayCommand]
    private async Task ActivateAsync(LoginProfileViewModel? profile)
    {
        if (profile != null && profile != Selected)
            await Login.SelectProfileCommand.ExecuteAsync(profile);

        if (Login.IsLoading)
            return;

        if (Login.ShowContinue)
            await Login.ContinueCommand.ExecuteAsync(null);
        else if (Login.ShowPlayOffline)
            Login.PlayOfflineCommand.Execute(null);
        else
            ShowMethod();
    }

    [RelayCommand]
    private Task TryAgainAsync() => Login.TryAgainCommand.ExecuteAsync(null);

    /// <summary>On to how the account signs in: its provider's page, or the password on the keyboard.</summary>
    private void ShowMethod()
    {
        if (Login.ShowProviderStep || Login.ShowProviderOnly)
            Shell.NavigateTo(new BigScreenProviderViewModel(Shell, this));
        else if (Login.ShowProfilePassword)
            Shell.NavigateTo(new BigScreenPasswordViewModel(Shell, this));
    }

    /// <summary>The profile that was showing before adding one began, to go back to if it's abandoned.</summary>
    private LoginProfileViewModel? _beforeAdding;

    /// <summary>Adding a profile asks its questions on pages of their own, which come back here in between.</summary>
    private bool _isAdding;

    public override void OnShown()
    {
        if (!_isAdding)
            RestoreAfterAdding();
    }

    /// <summary>Back on the profiles after adding one was abandoned: the profile that was showing.</summary>
    private void RestoreAfterAdding()
    {
        if (_beforeAdding != null && Login.IsAddingProfile && !Login.IsLoading)
        {
            var error = Login.HasError ? Login.StatusMessage : null;

            Login.ShowProfile(_beforeAdding);

            if (error != null)
            {
                Login.StatusMessage = error;
                Login.HasError = true;
            }
        }

        _beforeAdding = null;
    }

    /// <summary>
    /// Adds a profile one question at a time, each on a page of its own: which server, who, then how
    /// that account signs in. A server without passwords skips who. Backing out of any of them
    /// leaves the profiles as they were.
    /// </summary>
    [RelayCommand]
    private async Task AddProfileAsync()
    {
        var previous = Selected;
        var title = Localize(Strings.Authentication.Profiles.Add);

        var servers = Login.Servers.ToList();
        var options = servers
            .Select(s => new BigScreenPickerOption(s.Name, s.HasName ? s.DisplayAddress : null))
            .Append(new BigScreenPickerOption(Localize(Strings.Authentication.Profiles.OtherAddress)))
            .ToList();

        var picked = await Shell.PickAsync(title, options, Localize(Strings.Authentication.Profiles.AddSubtitle));

        if (picked is not { } index)
            return;

        string? serverName;
        string? address = null;

        if (index < servers.Count)
            serverName = servers[index].Name;
        else
        {
            address = (await Shell.AskForTextAsync(Localize(Strings.Authentication.Server.Address.Label)))?.Trim();
            serverName = address;

            if (string.IsNullOrWhiteSpace(address))
                return;
        }

        _beforeAdding = previous;
        _isAdding = true;

        try
        {
            await AskWhoAsync(servers, index, address, serverName);
        }
        finally
        {
            _isAdding = false;
        }
    }

    private async Task AskWhoAsync(List<LoginServerOption> servers, int index, string? address, string? serverName)
    {
        Login.ShowAddProfile();

        if (index < servers.Count)
            await Login.SelectServerCommand.ExecuteAsync(servers[index]);
        else
        {
            Login.SelectOtherServerCommand.Execute(null);
            Login.OtherServerAddress = address!;
            await Login.PrepareChosenServerAsync();
        }

        if (!Login.IsProviderOnlyServer)
        {
            var username = await Shell.AskForTextAsync(Localize(Strings.BigScreen.SignIn.UsernameOn, serverName));

            if (string.IsNullOrWhiteSpace(username))
            {
                RestoreAfterAdding();
                return;
            }

            Login.Username = username.Trim();
            await Login.ChooseMethodCommand.ExecuteAsync(null);

            if (Login.HasError)
            {
                RestoreAfterAdding();
                return;
            }
        }

        ShowMethod();
    }

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>();

        if (HasPrimary)
            hints.Add(new ButtonHint(GamepadButton.South, PrimaryLabel!, ActivateCommand));

        if (HasTryAgain)
            hints.Add(new ButtonHint(GamepadButton.North, Localize(Strings.Authentication.Profiles.TryAgain), TryAgainCommand));

        hints.Add(new ButtonHint(GamepadButton.West, Localize(Strings.Authentication.Profiles.Add), AddProfileCommand));

        Hints.ReplaceWith(hints);
    }

    private void OnLoginPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LoginViewModel.SelectedProfile):
                OnPropertyChanged(nameof(Selected));
                OnPropertyChanged(nameof(HasSelected));
                Refresh();
                break;

            case nameof(LoginViewModel.ShowContinue) or nameof(LoginViewModel.ShowPlayOffline)
                or nameof(LoginViewModel.ShowProfilePassword) or nameof(LoginViewModel.ShowProviderStep)
                or nameof(LoginViewModel.InstalledGameCount)
                or nameof(LoginViewModel.IsLoading) or nameof(LoginViewModel.HasError) or nameof(LoginViewModel.StatusMessage):
                Refresh();
                break;
        }
    }

    private void OnProfilesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        OnPropertyChanged(nameof(PrimaryLabel));
        OnPropertyChanged(nameof(HasPrimary));
        OnPropertyChanged(nameof(HasTryAgain));
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(HasMessage));
        UpdateHints();
    }

    public void Dispose()
    {
        Login.PropertyChanged -= OnLoginPropertyChanged;
        Login.Profiles.CollectionChanged -= OnProfilesChanged;
    }
}
