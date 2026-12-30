using System;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

/// <summary>
/// Big screen mode's pages to their views. Kept apart from the app's view registry, since these
/// views only make sense inside the big screen shell and its styles.
/// </summary>
public sealed class BigScreenViewLocator(Func<bool> isHandheld) : IDataTemplate
{
    public Control? Build(object? param) => param switch
    {
        BigScreenLibraryViewModel => new BigScreenLibraryView(),
        BigScreenDepotViewModel => new BigScreenDepotView(),
        BigScreenGameDetailViewModel => new BigScreenGameDetailView(),
        BigScreenDownloadsViewModel => new BigScreenDownloadsView(),
        BigScreenSearchViewModel => new BigScreenSearchView(),
        BigScreenBrowseViewModel => new BigScreenBrowseView(),
        BigScreenTextEntryViewModel => new BigScreenTextEntryView(),
        BigScreenSettingsViewModel => new BigScreenSettingsView(),
        BigScreenQuickSettingsViewModel => new BigScreenQuickSettingsView(),
        BigScreenManageViewModel => new BigScreenManageView(),
        BigScreenPickerViewModel => new BigScreenPickerView(),
        BigScreenSignInViewModel => new BigScreenSignInView(),
        BigScreenPasswordViewModel => new BigScreenPasswordView(),
        BigScreenProviderViewModel => new BigScreenProviderView(),
        _ => new TextBlock { Text = param?.GetType().Name },
    };

    public bool Match(object? data) => data is BigScreenPageViewModel;

    /// <summary>Whether pages are being built for a handheld; views read the shell's flag themselves.</summary>
    public bool IsHandheld => isHandheld();
}
