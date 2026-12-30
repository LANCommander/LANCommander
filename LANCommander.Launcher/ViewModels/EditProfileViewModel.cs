using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.SDK.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels;

/// <summary>
/// Behind the Edit Profile dialog, where the player changes how others see them: their alias and
/// avatar, as far as the server's settings allow. A picked avatar goes to the server straight away;
/// the alias goes with Save, which then asks the dialog to close.
/// </summary>
public partial class EditProfileViewModel : ViewModelBase
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<EditProfileViewModel> _logger;

    /// <summary>Raised once the alias is saved, for the dialog to close.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>The title bar's profile, refreshed after each change so it shows the new alias and avatar.</summary>
    public ProfileViewModel Profile { get; }

    /// <summary>The alias as stored; blank when the player goes by their username.</summary>
    private string _savedAlias = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAliasModified))]
    [NotifyCanExecuteChangedFor(nameof(SaveAliasCommand))]
    private string _alias = string.Empty;

    public bool IsAliasModified => (Alias ?? string.Empty).Trim() != _savedAlias;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditAnything))]
    private bool _canChangeAlias;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditAnything))]
    private bool _canChangeAvatar;

    /// <summary>False until the server has said what it allows, so nothing is offered then taken away.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditAnything))]
    private bool _isLoaded;

    public bool CanEditAnything => !IsLoaded || CanChangeAlias || CanChangeAvatar;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveAliasCommand), nameof(RemoveAvatarCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    public EditProfileViewModel(IServiceProvider serviceProvider, ProfileViewModel profile)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<EditProfileViewModel>>();

        Profile = profile;

        ReadStoredAlias = ReadStoredAliasAsync;
        ReadEditingOptions = ReadEditingOptionsAsync;
    }

    private int _loadGeneration;

    /// <summary>The alias stored on this machine. Replaceable so tests can control when it arrives.</summary>
    internal Func<Task<string?>> ReadStoredAlias { get; set; }

    /// <summary>What the server lets the player change. Replaceable for tests.</summary>
    internal Func<Task<SDK.Models.ProfileEditingOptions>> ReadEditingOptions { get; set; }

    /// <summary>
    /// Fills the dialog in. It is already showing, and the alias box can be typed in, while this runs: what
    /// the player has typed by the time the stored alias arrives is theirs and is kept.
    /// </summary>
    public async Task LoadAsync()
    {
        var generation = ++_loadGeneration;

        IsLoaded = false;
        StatusMessage = null;
        ErrorMessage = null;

        Alias = _savedAlias;

        try
        {
            var stored = (await ReadStoredAlias())?.Trim() ?? string.Empty;

            if (generation != _loadGeneration)
                return;

            var typedMeanwhile = IsAliasModified;

            _savedAlias = stored;

            if (typedMeanwhile)
                OnAliasBaselineChanged();
            else
                Alias = stored;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read the local profile");
        }

        var options = await ReadEditingOptions();

        if (generation != _loadGeneration)
            return;

        CanChangeAlias = options.CanChangeAlias;
        CanChangeAvatar = options.CanChangeAvatar;
        IsLoaded = true;
    }

    /// <summary>The stored alias changed under an edit: whether it differs, and so whether Save applies, may have too.</summary>
    private void OnAliasBaselineChanged()
    {
        OnPropertyChanged(nameof(IsAliasModified));
        SaveAliasCommand.NotifyCanExecuteChanged();
    }

    private async Task<string?> ReadStoredAliasAsync()
    {
        using var scope = _serviceProvider.CreateScope();

        var user = await scope.ServiceProvider.GetRequiredService<UserService>().GetCurrentUser();

        return user?.Alias;
    }

    private async Task<SDK.Models.ProfileEditingOptions> ReadEditingOptionsAsync()
    {
        using var scope = _serviceProvider.CreateScope();

        return await scope.ServiceProvider.GetRequiredService<ProfileService>().GetEditingOptionsAsync();
    }

    private bool CanSaveAlias() => !IsBusy && IsAliasModified;

    [RelayCommand(CanExecute = nameof(CanSaveAlias))]
    private async Task SaveAliasAsync()
    {
        var saved = await RunAsync(Localize(Strings.Profile.Alias.Saved), async profileService =>
        {
            await profileService.ChangeAlias((Alias ?? string.Empty).Trim());

            _savedAlias = (await ReadStoredAlias())?.Trim() ?? string.Empty;
            Alias = _savedAlias;
        });

        if (saved)
            CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Uploads a picked image as the avatar. The view does the picking.</summary>
    public Task<bool> ChangeAvatarAsync(string path) =>
        RunAsync(Localize(Strings.Profile.Avatar.Updated), profileService => profileService.ChangeAvatarAsync(path));

    private bool CanRemoveAvatar() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRemoveAvatar))]
    private async Task RemoveAvatarAsync() =>
        await RunAsync(Localize(Strings.Profile.Avatar.Removed), profileService => profileService.RemoveAvatarAsync());

    /// <returns>Whether the change was made.</returns>
    private async Task<bool> RunAsync(string success, Func<ProfileService, Task> change)
    {
        if (IsBusy)
            return false;

        IsBusy = true;
        StatusMessage = null;
        ErrorMessage = null;

        try
        {
            using var scope = _serviceProvider.CreateScope();

            await change(scope.ServiceProvider.GetRequiredService<ProfileService>());

            await Profile.RefreshAsync();

            StatusMessage = success;

            return true;
        }
        catch (ProfileUpdateException ex)
        {
            _logger.LogWarning("The server refused a profile change: {Message}", ex.Message);

            ErrorMessage = ex.Message;

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not change the profile");

            ErrorMessage = Localize(Strings.Profile.Edit.ChangeFailed);

            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
