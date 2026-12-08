using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Sound;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>
/// A game's Manage dialog as a page, laid out like Settings: its sections (Options, Compatibility,
/// Modify, Versions, Saves, a plugin's) down a rail, the selected one beside it. The sections are the
/// desktop dialog's own view models; only how they're drawn differs. X runs a section's action
/// (Save, Apply, Upload); B leaves.
/// </summary>
public partial class BigScreenManageViewModel : BigScreenPageViewModel, IDisposable
{
    private readonly TaskCompletionSource _closed = new();
    private bool _closing;

    public BigScreenManageViewModel(BigScreenShellViewModel shell, ManageOverlayViewModel manage) : base(shell)
    {
        Manage = manage;
        Sections = manage.Sections.Select(s => new BigScreenManageSection(this, s)).ToList();

        manage.RequestClose += OnRequestClose;

        foreach (var section in Sections)
            section.Section.PropertyChanged += OnSectionPropertyChanged;

        Select(Sections.FirstOrDefault(s => ReferenceEquals(s.Section, manage.SelectedSection)) ?? Sections.FirstOrDefault());
    }

    public ManageOverlayViewModel Manage { get; }

    public override string? StripTitle => Manage.DialogTitle;

    // The strip's title is the way back, as in Settings
    public override string? BackLabel => null;

    public IReadOnlyList<BigScreenManageSection> Sections { get; }

    [ObservableProperty]
    private BigScreenManageSection? _selectedSection;

    /// <summary>The row a picker or the keyboard was opened from, to put focus back on.</summary>
    public object? ReturnTo { get; set; }

    /// <summary>Closes when the page is left, however it's left.</summary>
    public Task Closed => _closed.Task;

    /// <summary>Raised when a section is selected, so the view can bring its content's top into view.</summary>
    public event EventHandler? SectionChanged;

    public void Select(BigScreenManageSection? section)
    {
        if (section == null || ReferenceEquals(section, SelectedSection))
            return;

        foreach (var other in Sections)
            other.IsSelected = ReferenceEquals(other, section);

        SelectedSection = section;
        Manage.SelectedSection = section.Section;

        UpdateHints();
        SectionChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private Task RunActionAsync() => SelectedSection?.Section.RunActionCommand.ExecuteAsync(null) ?? Task.CompletedTask;

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>
        {
            new(GamepadButton.South, Localize(Strings.BigScreen.Hints.Select)),
        };

        if (SelectedSection?.Section is { HasAction: true } section)
            hints.Add(new ButtonHint(GamepadButton.West, section.ActionText!, RunActionCommand) { Sound = UiSound.Select });

        hints.Add(BackHint());

        Hints.ReplaceWith(hints);
        Caption = SelectedSection?.Section.Status;
    }

    private void OnSectionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, SelectedSection?.Section))
            return;

        // The section's last word (Saved, a failure) shows on the right of the hint bar
        if (e.PropertyName is nameof(ManageSectionViewModel.Status) or nameof(ManageSectionViewModel.IsBusy))
            Caption = SelectedSection?.Section.IsBusy == true ? Localize(Strings.BigScreen.Manage.Working) : SelectedSection?.Section.Status;
    }

    private void OnRequestClose(object? sender, EventArgs e)
    {
        // A section that's done its work (a reinstall queued) closes the page, as it would the dialog
        if (!_closing && ReferenceEquals(Shell.CurrentPage, this))
            Shell.GoBack();
    }

    public override void OnHidden()
    {
        // Covered by a picker or the keyboard: still open. Gone from the stack: closed.
        if (!Shell.IsInHistory(this))
            Close();
    }

    /// <summary>Dropped from under another page (a tab switched to): closed all the same.</summary>
    public void Dispose() => Close();

    private void Close()
    {
        if (_closing)
            return;

        _closing = true;
        Manage.RequestClose -= OnRequestClose;

        foreach (var section in Sections)
            section.Section.PropertyChanged -= OnSectionPropertyChanged;

        _closed.TrySetResult();
    }
}

/// <summary>A section on the Manage page's rail.</summary>
public sealed partial class BigScreenManageSection(BigScreenManageViewModel page, ManageSectionViewModel section) : ObservableObject
{
    public ManageSectionViewModel Section { get; } = section;

    public string Title => Section.Title;

    public string Icon => string.IsNullOrEmpty(Section.IconValue) ? "PuzzlePiece" : Section.IconValue;

    public object Content => Section.Content;

    [ObservableProperty]
    private bool _isSelected;

    [RelayCommand]
    private void Select() => page.Select(this);
}
