using System.Collections.Generic;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Sound;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>
/// MENU opens this over whatever you were doing: only what a player changes mid-session — volume,
/// brightness, where sound goes, controllers, Bluetooth, the network, battery and power. Everything
/// else is in Settings.
/// </summary>
public partial class BigScreenQuickSettingsViewModel : BigScreenPageViewModel
{
    public BigScreenQuickSettingsViewModel(BigScreenShellViewModel shell) : base(shell)
    {
        System = shell.System;
        System.PropertyChanged += OnSystemPropertyChanged;

        Hints.ReplaceWith(new List<ButtonHint>
        {
            new(GamepadButton.South, Localize(Strings.BigScreen.Hints.Change)),
            new(GamepadButton.East, Localize(Strings.BigScreen.Hints.Close), shell.ToggleQuickSettingsCommand) { Sound = UiSound.Close },
        });

        UpdateCaption();
    }

    public BigScreenSystemViewModel System { get; }

    public BigScreenStatusViewModel Status => Shell.Status;

    /// <summary>A handheld has a screen of its own to dim; a TV is dimmed with its remote.</summary>
    public bool ShowBrightness => System.IsBrightnessSupported || Shell.IsHandheld;

    public string LeaveLabel => Shell.IsHandheld ? Localize(Strings.BigScreen.Power.QuitToDesktop) : Localize(Strings.BigScreen.Power.LeaveBigScreen);

    [RelayCommand]
    private void OpenAudio() => Shell.ShowSettingsCommand.Execute(BigScreenSettingsViewModel.AudioKey);

    [RelayCommand]
    private void OpenControllers() => Shell.ShowSettingsCommand.Execute(BigScreenSettingsViewModel.ControllersKey);

    [RelayCommand]
    private void OpenNetwork() => Shell.ShowSettingsCommand.Execute(BigScreenSettingsViewModel.NetworkKey);

    [RelayCommand]
    private void OpenBluetooth() => Shell.ShowSettingsCommand.Execute(BigScreenSettingsViewModel.BluetoothKey);

    [RelayCommand]
    private void OpenAllSettings() => Shell.ShowSettingsCommand.Execute(null);

    public override void OnShown()
    {
        _ = System.RefreshAsync();
        OnPropertyChanged(nameof(ShowBrightness));
        OnPropertyChanged(nameof(LeaveLabel));
    }

    private void OnSystemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BigScreenSystemViewModel.IsBrightnessSupported))
        {
            OnPropertyChanged(nameof(ShowBrightness));
            UpdateCaption();
        }
    }

    private void UpdateCaption() =>
        Caption = Shell.IsHandheld && !System.IsBrightnessSupported
            ? Localize(Strings.BigScreen.QuickSettings.BrightnessUnavailable)
            : Status.IsVolumeSupported ? Localize(Strings.BigScreen.QuickSettings.VolumeCaption) : null;
}
