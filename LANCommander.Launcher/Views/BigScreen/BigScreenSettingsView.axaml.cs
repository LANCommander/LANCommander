using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenSettingsView : UserControl, IBigScreenPageView
{
    private BigScreenSettingsViewModel? _viewModel;

    public BigScreenSettingsView()
    {
        InitializeComponent();

        AddHandler(GotFocusEvent, OnGotFocus);
        AddHandler(GamepadInput.ButtonPressedEvent, OnGamepadButton);
        AddHandler(KeyDownEvent, OnKeyDown);
    }

    /// <summary>B inside a section goes back to the rail first, as TV settings do; B on the rail leaves.</summary>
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

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel != null)
            _viewModel.SectionFocusRequested -= OnSectionFocusRequested;

        _viewModel = DataContext as BigScreenSettingsViewModel;

        if (_viewModel != null)
            _viewModel.SectionFocusRequested += OnSectionFocusRequested;
    }

    /// <summary>Opens on the selected section in the rail.</summary>
    public void FocusDefault()
    {
        var selected = Rail.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.DataContext is BigScreenSettingsSection { IsSelected: true });

        if (!BigScreenFocusHelper.Focus(selected))
            BigScreenShellView.FocusFirst(Rail);
    }

    private void OnGotFocus(object? sender, GotFocusEventArgs e)
    {
        if (_viewModel == null || e.Source is not Control source)
            return;

        // Moving along the rail shows each section, as TV settings do; Right goes into it
        if (source.DataContext is BigScreenSettingsSection section && Rail.IsVisualAncestorOf(source))
        {
            if (!section.IsSelected)
            {
                _viewModel.SelectSectionCommand.Execute(section);
                ContentScroller.Offset = default;

                // A new section: Right comes in at its top, not where the last one was left
                BigScreenNavigation.Forget(ContentGroup);
            }

            _viewModel.FocusedItem = null;
            return;
        }

        // X and Y act on the focused row (a controller to identify, a device to pair)
        _viewModel.FocusedItem = source.DataContext switch
        {
            ConnectedController or BluetoothDeviceItem or WirelessNetworkItem or AudioOutputItem => source.DataContext,
            _ => null,
        };
    }

    // Opened on a section from quick settings: put focus in it
    private void OnSectionFocusRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(FocusDefault, DispatcherPriority.Loaded);
}
