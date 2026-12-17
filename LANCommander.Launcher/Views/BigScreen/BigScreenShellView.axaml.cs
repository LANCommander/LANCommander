using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.Services.Sound;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

/// <summary>
/// Pages implement this to put focus somewhere sensible when they come on screen: the game that had
/// it last, the first cover, the selected settings section.
/// </summary>
public interface IBigScreenPageView
{
    void FocusDefault();
}

public partial class BigScreenShellView : UserControl
{
    private static readonly Uri TelevisionResources = new("avares://LANCommander.Launcher/Theme/BigScreenTelevision.axaml");
    private static readonly Uri HandheldResources = new("avares://LANCommander.Launcher/Theme/BigScreenHandheld.axaml");

    private BigScreenShellViewModel? _viewModel;
    private IInputElement? _focusBeforeQuickSettings;
    private ResourceInclude? _layoutResources;

    public BigScreenShellView()
    {
        InitializeComponent();

        PageHost.ContentTemplate = new BigScreenViewLocator(() => _viewModel?.IsHandheld ?? false);
        QuickSettingsHost.ContentTemplate = PageHost.ContentTemplate;

        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnArrowKey, RoutingStrategies.Tunnel);
        AddHandler(ScrollViewer.ScrollChangedEvent, OnScrollChanged);
        AddHandler(GotFocusEvent, OnGotFocus, RoutingStrategies.Bubble);
        AddHandler(ToggleButton.IsCheckedChangedEvent, OnToggled, RoutingStrategies.Bubble);

        ApplyLayout(handheld: false);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as BigScreenShellViewModel;

        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.IsOnScreen = this.IsAttachedToVisualTree();
            ApplyLayout(_viewModel.IsHandheld);
            _viewModel.Start();
        }
    }

    private TopLevel? _topLevel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // On the window rather than here: with nothing focused yet, a press is raised on the window
        // itself, which a handler on this view would never see
        _topLevel = TopLevel.GetTopLevel(this);
        _topLevel?.AddHandler(GamepadInput.ButtonPressedEvent, OnGamepadButton);

        if (_viewModel != null)
            _viewModel.IsOnScreen = true;

        FocusPageSoon();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        _topLevel?.RemoveHandler(GamepadInput.ButtonPressedEvent, OnGamepadButton);
        _topLevel = null;

        if (_viewModel != null)
            _viewModel.IsOnScreen = false;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(BigScreenShellViewModel.CurrentPage):
                FocusPageSoon();
                break;

            case nameof(BigScreenShellViewModel.Layout):
                ApplyLayout(_viewModel!.IsHandheld);

                // The page's view depends on the layout, so build it again
                PageHost.Content = null;
                PageHost.Content = _viewModel.CurrentPage;
                QuickSettingsHost.Content = null;
                QuickSettingsHost.Content = _viewModel.QuickSettings;
                FocusPageSoon();
                break;

            case nameof(BigScreenShellViewModel.IsQuickSettingsOpen):
                if (_viewModel!.IsQuickSettingsOpen)
                {
                    _focusBeforeQuickSettings = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                    Dispatcher.UIThread.Post(() => FocusFirst(QuickSettingsHost), DispatcherPriority.Loaded);
                }
                else
                {
                    var previous = _focusBeforeQuickSettings;
                    _focusBeforeQuickSettings = null;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (previous is InputElement { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } element && ((Visual)element).IsAttachedToVisualTree())
                            element.Focus(NavigationMethod.Directional);
                        else
                            FocusPage();
                    }, DispatcherPriority.Loaded);
                }
                break;
        }
    }

    /// <summary>Swaps in the TV's or the handheld's sizes. Everything sized with DynamicResource follows.</summary>
    private void ApplyLayout(bool handheld)
    {
        if (_layoutResources != null)
            Resources.MergedDictionaries.Remove(_layoutResources);

        _layoutResources = new ResourceInclude(handheld ? HandheldResources : TelevisionResources)
        {
            Source = handheld ? HandheldResources : TelevisionResources,
        };

        Resources.MergedDictionaries.Add(_layoutResources);
    }

    private void FocusPageSoon() => Dispatcher.UIThread.Post(FocusPage, DispatcherPriority.Loaded);

    private void FocusPage()
    {
        if (_viewModel?.IsQuickSettingsOpen == true)
            return;

        var view = PageHost.GetVisualDescendants().OfType<IBigScreenPageView>().FirstOrDefault();

        if (view != null)
            view.FocusDefault();
        else
            FocusFirst(PageHost);
    }

    internal static void FocusFirst(Control root)
    {
        var target = root.GetVisualDescendants()
            .OfType<InputElement>()
            .FirstOrDefault(e => e.Focusable && e.IsEffectivelyVisible && e.IsEffectivelyEnabled && e is not ScrollViewer and not ItemsControl);

        target?.Focus(NavigationMethod.Directional);
    }

    // ── Input ───────────────────────────────────────────────────────────────────────────────────────

    private void OnGamepadButton(object? sender, GamepadButtonEventArgs e)
    {
        if (_viewModel == null)
            return;

        // Presses from a dialog over the window (a game's Manage, the lightbox) are the dialog's
        if (e.Source is Visual source && !ReferenceEquals(source, _topLevel) && !this.IsVisualAncestorOf(source))
            return;

        ShowPressed(e.Button);

        if (_viewModel.HandleButton(e.Button))
        {
            e.Handled = true;
            return;
        }

        // A falls through to the focused control as Enter
        if (e.Button == GamepadButton.South)
            _viewModel.Sounds.Play(UiSound.Select);

        // The D-pad becomes an arrow key once this returns; if focus is still here afterwards, it hit an edge
        // (a slider takes Left and Right itself, and says so with its own sound)
        if (e.Button is GamepadButton.DPadUp or GamepadButton.DPadDown or GamepadButton.DPadLeft or GamepadButton.DPadRight)
        {
            var before = _topLevel?.FocusManager?.GetFocusedElement();

            if (before is Slider && e.Button is GamepadButton.DPadLeft or GamepadButton.DPadRight)
            {
                _viewModel.Sounds.Play(UiSound.Toggle);
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (before != null && ReferenceEquals(before, _topLevel?.FocusManager?.GetFocusedElement()))
                    _viewModel?.Sounds.Play(UiSound.Boundary);
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// Arrows, from the D-pad or a keyboard, move focus the way <see cref="BigScreenNavigation"/> says,
    /// within quick settings while it's open and otherwise across the strip and the page.
    /// </summary>
    private void OnArrowKey(object? sender, KeyEventArgs e)
    {
        NavigationDirection? direction = e.Key switch
        {
            Key.Up => NavigationDirection.Up,
            Key.Down => NavigationDirection.Down,
            Key.Left => NavigationDirection.Left,
            Key.Right => NavigationDirection.Right,
            _ => null,
        };

        if (direction is not { } d || e.KeyModifiers != KeyModifiers.None || e.Source is not InputElement current)
            return;

        Visual scope = _viewModel?.IsQuickSettingsOpen == true ? QuickSettingsHost : Root;

        if (!scope.IsVisualAncestorOf((Visual)current))
            return;

        if (BigScreenNavigation.Move(scope, current, d))
            e.Handled = true;
    }

    /// <summary>A view's top fades only once it has scrolled; at rest its first line is at full strength.</summary>
    private static void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source is ScrollViewer { Classes: var classes } scroller && classes.Contains("BsFadeTop"))
            classes.Set("Scrolled", scroller.Offset.Y > 1);
    }

    private void OnToggled(object? sender, RoutedEventArgs e)
    {
        // Rows draw a non-interactive switch that follows the row; only the row's own change counts
        if (e.Source is ToggleButton { Focusable: true })
            _viewModel?.Sounds.Play(UiSound.Toggle);
    }

    /// <summary>A keyboard stands in for a pad: Escape is B, F1 is MENU, F2 is VIEW, F3 is X and F4 is Y.</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel == null || e.Handled || e.KeyDeviceType == KeyDeviceType.Gamepad && e.Key != Key.Escape)
            return;

        GamepadButton? button = e.Key switch
        {
            Key.Escape => GamepadButton.East,
            Key.F1 => GamepadButton.Menu,
            Key.F2 => GamepadButton.View,
            Key.F3 => GamepadButton.West,
            Key.F4 => GamepadButton.North,
            Key.PageUp => GamepadButton.LeftShoulder,
            Key.PageDown => GamepadButton.RightShoulder,
            _ => null,
        };

        if (button is not { } b)
            return;

        if (e.KeyDeviceType != KeyDeviceType.Gamepad)
            ShowPressed(b);

        if (_viewModel.HandleButton(b))
            e.Handled = true;
    }

    // Long enough to see on a TV with input lag, short enough not to linger after the action
    private static readonly TimeSpan PressedFlash = TimeSpan.FromMilliseconds(120);

    /// <summary>
    /// A pad's presses arrive as a single event, with no button-up to show pressed between, so a press
    /// shows for a moment instead: the hint for that button inverts its glyph, and A presses the focused
    /// control the way a click would. Only fills change, so nothing moves.
    /// </summary>
    private void ShowPressed(GamepadButton button)
    {
        if (_viewModel == null)
            return;

        foreach (var hint in _viewModel.Hints.Concat(_viewModel.RightHints))
        {
            if (hint.Button != button && hint.PairedButton != button)
                continue;

            hint.IsPressed = true;
            DispatcherTimer.RunOnce(() => hint.IsPressed = false, PressedFlash);
        }

        if (button == GamepadButton.South && _topLevel?.FocusManager?.GetFocusedElement() is Button { Classes: var classes } && classes.Contains("Bs"))
        {
            classes.Set("Pressed", true);
            DispatcherTimer.RunOnce(() => classes.Set("Pressed", false), PressedFlash);
        }
    }

    private void OnGotFocus(object? sender, GotFocusEventArgs e)
    {
        if (e.NavigationMethod == NavigationMethod.Directional)
            _viewModel?.Sounds.Play(UiSound.Move);

        if (e.Source is InputElement focused)
            BigScreenNavigation.Remember(focused);

        // ScrollViewers here don't scroll on focus themselves (see BigScreen.axaml): they would put the
        // item flush against the edge. This asks for the item plus the safe margin beside it and room
        // above for its shelf's heading.
        if (e.Source is Control { Bounds: { Width: > 0, Height: > 0 } bounds } control && control.Focusable)
        {
            var side = this.TryFindResource("BsSafe", out var safe) && safe is double s ? s : 64;

            control.BringIntoView(new Rect(-side, -RoomAbove, bounds.Width + side * 2, bounds.Height + RoomAbove + RoomBelow));
        }
    }

    // In the control's own (design) pixels: a kicker and its gap above, clear of the scrolled fade
    // (BsFadeTop, 92), and the lift and ring below
    private const double RoomAbove = 100;
    private const double RoomBelow = 32;

    private void Scrim_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel != null)
            _viewModel.IsQuickSettingsOpen = false;
    }
}
