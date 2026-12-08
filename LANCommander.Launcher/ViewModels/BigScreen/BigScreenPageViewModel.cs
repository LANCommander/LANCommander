using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.Input;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>The pages the top strip's tabs lead to.</summary>
public enum BigScreenTab { Library, Depot, Downloads }

/// <summary>
/// A page in big screen mode. It says what its buttons do through <see cref="Hints"/>, which the hint
/// bar draws and which the shell runs when a button is pressed.
/// </summary>
public abstract partial class BigScreenPageViewModel : ViewModelBase
{
    protected BigScreenPageViewModel(BigScreenShellViewModel shell)
    {
        Shell = shell;
    }

    public BigScreenShellViewModel Shell { get; }

    /// <summary>The hints on the left of the bar, in the order they're drawn.</summary>
    public ObservableCollection<ButtonHint> Hints { get; } = new();

    /// <summary>A line of help on the right of the bar, such as why a setting is unavailable.</summary>
    [ObservableProperty]
    private string? _caption;

    /// <summary>The tab highlighted in the top strip, or null for a page that shows a back button instead.</summary>
    public virtual BigScreenTab? Tab => null;

    /// <summary>The title the top strip shows in place of tabs, as Settings does; null for none.</summary>
    public virtual string? StripTitle => null;

    /// <summary>Where B goes from here, for the top strip's back button; null on a tab's own page.</summary>
    public virtual string? BackLabel => null;

    /// <summary>The width, in design pixels, the page is laid out at before scaling to the screen.</summary>
    public virtual double DesignWidth(bool handheld) => handheld ? 1280 : 1920;

    /// <summary>Called each time the page comes on screen.</summary>
    public virtual void OnShown() { }

    /// <summary>Called each time the page leaves the screen, including for one stacked on top of it.</summary>
    public virtual void OnHidden() { }

    /// <summary>B: back to where this page was opened from. Clickable, for a pointer.</summary>
    protected ButtonHint BackHint(string? label = null) =>
        new(GamepadButton.East, label ?? Localize(Strings.BigScreen.Hints.Back), GoBackCommand) { Sound = UiSound.Back };

    [RelayCommand]
    private void GoBack() => Shell.GoBack();

    /// <summary>
    /// Acts on a button the focused control didn't. The default runs the matching hint's command;
    /// return true when the press was used.
    /// </summary>
    public virtual bool HandleButton(GamepadButton button) =>
        Hints.FirstOrDefault(h => h.Button == button || h.PairedButton == button)?.TryInvoke(button) ?? false;
}
