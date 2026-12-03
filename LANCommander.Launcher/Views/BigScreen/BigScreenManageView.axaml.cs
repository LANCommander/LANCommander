using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenManageView : UserControl, IBigScreenPageView
{
    /// <summary>The fold's caret: down to open, up once open.</summary>
    public static readonly IValueConverter ExpandIcon = new FuncValueConverter<bool, string>(open => open ? "CaretUp" : "CaretDown");

    private BigScreenManageViewModel? _viewModel;

    public BigScreenManageView()
    {
        InitializeComponent();

        AddHandler(Button.ClickEvent, OnRowClick);
        AddHandler(GamepadInput.ButtonPressedEvent, OnGamepadButton);
        AddHandler(KeyDownEvent, OnKeyDown);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel != null)
            _viewModel.SectionChanged -= OnSectionChanged;

        _viewModel = DataContext as BigScreenManageViewModel;

        if (_viewModel != null)
            _viewModel.SectionChanged += OnSectionChanged;
    }

    /// <summary>
    /// Opens on the selected section in the rail, or, back from a picker or the keyboard (which rebuild
    /// this view), on the row it was opened from.
    /// </summary>
    public void FocusDefault()
    {
        if (_viewModel?.ReturnTo is { } item)
        {
            _viewModel.ReturnTo = null;

            var row = ContentGroup.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => ReferenceEquals(b.DataContext, item) && (b.Classes.Contains("Pick") || b.Classes.Contains("Type")));

            if (BigScreenFocusHelper.Focus(row))
                return;
        }

        var selected = Rail.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.DataContext is BigScreenManageSection { IsSelected: true });

        if (!BigScreenFocusHelper.Focus(selected))
            BigScreenShellView.FocusFirst(Rail);
    }

    private void OnSectionChanged(object? sender, EventArgs e)
    {
        ContentScroller.Offset = default;

        // A new section: Right comes in at its top
        BigScreenNavigation.Forget(ContentGroup);
    }

    // ── B: back to the rail from a section, as in Settings ──────────────────────────────────────────

    private void OnGamepadButton(object? sender, GamepadButtonEventArgs e)
    {
        if (e.Button == GamepadButton.East && BackToRail())
            e.Handled = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyDeviceType != KeyDeviceType.Gamepad && BackToRail())
            e.Handled = true;
    }

    private bool BackToRail()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;

        if (focused == null || !ContentGroup.IsVisualAncestorOf(focused))
            return false;

        FocusDefault();
        return true;
    }

    // ── Rows that open a picker or the keyboard ─────────────────────────────────────────────────────

    private async void OnRowClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel == null || e.Source is not Button { DataContext: { } item } button)
            return;

        if (button.Classes.Contains("Pick"))
        {
            e.Handled = true;
            _viewModel.ReturnTo = item;
            await PickAsync(_viewModel.Shell, item);
        }
        else if (button.Classes.Contains("Type"))
        {
            e.Handled = true;
            _viewModel.ReturnTo = item;
            await TypeAsync(_viewModel.Shell, item);
        }
    }

    /// <summary>The dropdown <paramref name="item"/> would have had, as a picker.</summary>
    private static async Task PickAsync(BigScreenShellViewModel shell, object item)
    {
        switch (item)
        {
            case ChoiceOptionViewModel choice:
                if (await Pick(shell, choice.DisplayName, choice.Description, choice.Choices, c => c.Label, choice.SelectedChoice) is { } picked)
                    choice.SelectedChoice = picked;
                break;

            case InterposerChoiceRowViewModel row:
                if (await Pick(shell, row.DisplayName, row.Description, row.Items, i => i.Label, row.SelectedItem) is { } item2)
                    row.SelectedItem = item2;
                break;

            case InterposerDeviceFilterViewModel filter:
                if (await Pick(shell, filter.Title, filter.Description, filter.Modes, m => m.Label, filter.SelectedMode) is { } mode)
                    filter.SelectedMode = mode;
                break;

            case AudioDirectionFilterViewModel direction:
                if (await Pick(shell, direction.Title, null, direction.Modes, m => m.Label, direction.SelectedMode) is { } audioMode)
                    direction.SelectedMode = audioMode;
                break;

            case InstallOptionsViewModel install:
                if (await Pick(shell, Localize(Strings.BigScreen.Manage.InstallDirectory), null, install.InstallDirectories, d => d, install.SelectedInstallDirectory) is { } directory)
                    install.SelectedInstallDirectory = directory;
                break;
        }
    }

    private static async Task<T?> Pick<T>(BigScreenShellViewModel shell, string title, string? description, IEnumerable<T> items, Func<T, string> label, T? current)
        where T : class
    {
        var list = items.ToList();
        var options = list.Select(i => new BigScreenPickerOption(label(i)) { IsSelected = Equals(i, current) }).ToList();

        return await shell.PickAsync(title, options, description) is { } index ? list[index] : null;
    }

    /// <summary>The text or number box <paramref name="item"/> would have had, as the keyboard.</summary>
    private static async Task TypeAsync(BigScreenShellViewModel shell, object item)
    {
        switch (item)
        {
            case StringOptionViewModel text:
                if (await shell.AskForTextAsync(text.DisplayName, initial: text.Value) is { } value)
                    text.Value = value;
                break;

            case IntOptionViewModel number:
                if (await AskForNumber(shell, number.DisplayName, number.Value) is { } integer)
                    number.Value = integer.Value;
                break;

            case InterposerTextRowViewModel row:
                if (await shell.AskForTextAsync(row.DisplayName, initial: row.Text) is { } rowText)
                    row.Text = rowText;
                break;

            case InterposerNumberRowViewModel row:
                if (await AskForNumber(shell, row.DisplayName, row.Value) is { } rowNumber)
                    row.Value = rowNumber.Value;
                break;
        }
    }

    /// <summary>A number on the keyboard: a whole number replaces it, an empty answer clears it, anything else leaves it.</summary>
    private static async Task<NumberAnswer?> AskForNumber(BigScreenShellViewModel shell, string prompt, decimal? current)
    {
        var text = await shell.AskForTextAsync(prompt, initial: current?.ToString("0", CultureInfo.CurrentCulture));

        if (text == null)
            return null;

        if (string.IsNullOrWhiteSpace(text))
            return new NumberAnswer(null);

        return long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var parsed)
            ? new NumberAnswer(parsed)
            : null;
    }

    private sealed record NumberAnswer(decimal? Value);
}
