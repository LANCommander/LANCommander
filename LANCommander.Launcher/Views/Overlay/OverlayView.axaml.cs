using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LANCommander.Launcher.ViewModels.Overlay;

namespace LANCommander.Launcher.Views.Overlay;

/// <summary>
/// The in-game overlay. Code-behind handles what XAML can't: placing floating windows the first time
/// they open, dragging them by their title bars, Escape to close the overlay, Enter to send a chat
/// message, and keeping the chat scrolled to its newest message.
/// </summary>
public partial class OverlayView : UserControl
{
    // Offset between windows opened while others are already open, so they don't stack exactly
    private const double CascadeStep = 24;

    private OverlayViewModel? _viewModel;

    // The window being dragged, where the pointer started on the canvas, and where the window was
    private OverlayWindowViewModel? _dragging;
    private Point _dragStart;
    private Point _dragOrigin;

    public OverlayView()
    {
        InitializeComponent();

        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerCaptureLostEvent, (_, _) => _dragging = null, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(ScrollViewer.ScrollChangedEvent, OnScrollChanged, RoutingStrategies.Bubble);

        WindowLayer.SizeChanged += (_, _) => KeepWindowsOnScreen();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel != null)
        {
            foreach (var window in _viewModel.Windows)
                window.PropertyChanged -= OnWindowPropertyChanged;
            _viewModel.ChatWindow.ScrollToEndRequested -= OnChatScrollToEndRequested;
        }

        _viewModel = DataContext as OverlayViewModel;

        if (_viewModel != null)
        {
            foreach (var window in _viewModel.Windows)
                window.PropertyChanged += OnWindowPropertyChanged;
            _viewModel.ChatWindow.ScrollToEndRequested += OnChatScrollToEndRequested;
        }
    }

    // ── Placement ────────────────────────────────────────────────────────────

    private void OnWindowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(OverlayWindowViewModel.IsOpen) || sender is not OverlayWindowViewModel { IsOpen: true } window)
            return;

        // Placed after layout, once the window has a size to centre
        if (!window.IsPlaced)
            Dispatcher.UIThread.Post(() => Place(window), DispatcherPriority.Loaded);
        else
            Dispatcher.UIThread.Post(() => Clamp(window), DispatcherPriority.Loaded);
    }

    /// <summary>Centres a window the first time it opens, stepped down-right of any already open.</summary>
    private void Place(OverlayWindowViewModel window)
    {
        if (_viewModel == null || ContainerFor(window) is not { } container)
            return;

        var size = container.Bounds.Size;
        var area = WindowLayer.Bounds.Size;
        var cascade = _viewModel.Windows.Count(w => w != window && w.IsOpen) * CascadeStep;

        window.X = Math.Max(0, (area.Width - size.Width) / 2) + cascade;
        window.Y = Math.Max(0, (area.Height - size.Height) / 2) + cascade;

        Clamp(window);
    }

    /// <summary>Keeps a window's title bar reachable inside the overlay.</summary>
    private void Clamp(OverlayWindowViewModel window)
    {
        if (!window.IsPlaced || ContainerFor(window) is not { } container)
            return;

        var size = container.Bounds.Size;
        var area = WindowLayer.Bounds.Size;

        window.X = Math.Clamp(window.X, 0, Math.Max(0, area.Width - size.Width));
        window.Y = Math.Clamp(window.Y, 0, Math.Max(0, area.Height - size.Height));
    }

    private void KeepWindowsOnScreen()
    {
        if (_viewModel == null)
            return;

        foreach (var window in _viewModel.Windows.Where(w => w.IsOpen))
            Clamp(window);
    }

    /// <summary>The canvas child presenting a window.</summary>
    private Control? ContainerFor(OverlayWindowViewModel window)
        => WindowLayer.Children.FirstOrDefault(c => ReferenceEquals(c.DataContext, window) || ReferenceEquals((c as ContentControl)?.Content, window));

    /// <summary>The window a pointer event landed in, and whether it landed on that window's title bar.</summary>
    private (OverlayWindowViewModel? Window, bool OnTitleBar) HitWindow(RoutedEventArgs e)
    {
        var onTitleBar = false;

        for (var visual = e.Source as Visual; visual != null; visual = visual.GetVisualParent())
        {
            if (visual is Button)
                return (FindWindowAbove(visual), false); // The close button, not a drag

            if (visual is StyledElement { Classes: var classes } && classes.Contains("DragHandle"))
                onTitleBar = true;

            if (visual is ContentControl { Content: OverlayWindowViewModel window } && visual.GetVisualParent() == WindowLayer)
                return (window, onTitleBar);
        }

        return (null, false);
    }

    private OverlayWindowViewModel? FindWindowAbove(Visual visual)
        => visual.GetVisualAncestors()
            .OfType<ContentControl>()
            .FirstOrDefault(c => c.GetVisualParent() == WindowLayer)?.Content as OverlayWindowViewModel;

    // ── Dragging ─────────────────────────────────────────────────────────────

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel == null)
            return;

        var (window, onTitleBar) = HitWindow(e);
        if (window == null)
            return;

        // Clicking anywhere in a window raises it
        _viewModel.BringToFront(window);

        if (!onTitleBar || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _dragging = window;
        _dragStart = e.GetPosition(WindowLayer);
        _dragOrigin = new Point(window.X, window.Y);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragging is not { } window)
            return;

        var delta = e.GetPosition(WindowLayer) - _dragStart;
        window.X = _dragOrigin.X + delta.X;
        window.Y = _dragOrigin.Y + delta.Y;
        Clamp(window);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragging == null)
            return;

        _dragging = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    // ── Keyboard ─────────────────────────────────────────────────────────────

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel == null)
            return;

        switch (e.Key)
        {
            // Enter in the chat box sends; the chat window does the same
            case Key.Enter when e.Source is TextBox { Classes: var classes } && classes.Contains("ChatInput"):
                if (_viewModel.ChatWindow.Chat?.SendMessageCommand is { } send && send.CanExecute(null))
                    send.Execute(null);
                e.Handled = true;
                break;

            case Key.Escape:
                _viewModel.CloseOverlayCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    // ── Chat scrolling ───────────────────────────────────────────────────────

    private void OnChatScrollToEndRequested(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() => ChatScrollViewer()?.ScrollToEnd(), DispatcherPriority.Loaded);

    /// <summary>
    /// Follows new messages down while the player is reading the newest ones, and leaves them be
    /// while they have scrolled up to read back.
    /// </summary>
    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source is not ScrollViewer { Classes: var classes } viewer || !classes.Contains("ChatMessages"))
            return;

        if (e.ExtentDelta.Y <= 0)
            return;

        var previousExtent = viewer.Extent.Height - e.ExtentDelta.Y;
        var wasAtEnd = viewer.Offset.Y + viewer.Viewport.Height >= previousExtent - 8;

        if (wasAtEnd)
            viewer.ScrollToEnd();
    }

    private ScrollViewer? ChatScrollViewer()
        => this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(s => s.Classes.Contains("ChatMessages"));
}
