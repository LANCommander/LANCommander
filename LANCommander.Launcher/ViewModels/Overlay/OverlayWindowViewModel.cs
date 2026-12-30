using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LANCommander.Launcher.ViewModels.Overlay;

/// <summary>
/// A floating window inside the in-game overlay, opened from the dock. Position is in the overlay's
/// logical coordinates; <see cref="double.NaN"/> means "not placed yet", and the view centres the
/// window the first time it opens.
/// </summary>
public abstract partial class OverlayWindowViewModel : ObservableObject
{
    protected OverlayWindowViewModel(OverlayViewModel owner)
    {
        Owner = owner;
    }

    /// <summary>The overlay this window belongs to, for bindings that need the game's state.</summary>
    public OverlayViewModel Owner { get; }

    public abstract string Title { get; }

    /// <summary>Phosphor icon name shown in the window's title bar and the dock.</summary>
    public abstract string Glyph { get; }

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private double _x = double.NaN;
    [ObservableProperty] private double _y = double.NaN;
    [ObservableProperty] private int _zIndex;

    public bool IsPlaced => !double.IsNaN(X) && !double.IsNaN(Y);

    partial void OnIsOpenChanged(bool value)
    {
        if (value)
        {
            Owner.BringToFront(this);
            OnOpened();
        }
        else
            OnClosed();
    }

    protected virtual void OnOpened() { }
    protected virtual void OnClosed() { }

    [RelayCommand]
    public void Toggle() => IsOpen = !IsOpen;

    [RelayCommand]
    public void Close() => IsOpen = false;
}
