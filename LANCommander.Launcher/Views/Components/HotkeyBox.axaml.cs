using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using LANCommander.Launcher.Input;

namespace LANCommander.Launcher.Views.Components;

/// <summary>
/// A hotkey field that records what the user presses instead of taking typed text. Clicking it (or
/// pressing Enter or Space while it has focus) starts listening; the next key that isn't a modifier
/// becomes <see cref="Key"/>, with the modifiers held at the time as <see cref="Modifiers"/>. Esc
/// on its own, or moving focus away, cancels and keeps the hotkey as it was.
/// </summary>
public partial class HotkeyBox : UserControl
{
    public static readonly StyledProperty<Key> KeyProperty =
        AvaloniaProperty.Register<HotkeyBox, Key>(nameof(Key), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<KeyModifiers> ModifiersProperty =
        AvaloniaProperty.Register<HotkeyBox, KeyModifiers>(nameof(Modifiers), defaultBindingMode: BindingMode.TwoWay);

    public static readonly DirectProperty<HotkeyBox, bool> IsListeningProperty =
        AvaloniaProperty.RegisterDirect<HotkeyBox, bool>(nameof(IsListening), o => o.IsListening);

    public static readonly DirectProperty<HotkeyBox, IReadOnlyList<string>> KeysProperty =
        AvaloniaProperty.RegisterDirect<HotkeyBox, IReadOnlyList<string>>(nameof(Keys), o => o.Keys);

    private bool _isListening;
    private IReadOnlyList<string> _keys = [];

    public HotkeyBox()
    {
        InitializeComponent();

        // Tunnel, so the key reaches us before Tab moves focus or the page handles Esc
        AddHandler(KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyUpTunnel, RoutingStrategies.Tunnel);

        UpdateKeys();
    }

    public Key Key
    {
        get => GetValue(KeyProperty);
        set => SetValue(KeyProperty, value);
    }

    public KeyModifiers Modifiers
    {
        get => GetValue(ModifiersProperty);
        set => SetValue(ModifiersProperty, value);
    }

    /// <summary>Waiting for the user to press the new hotkey.</summary>
    public bool IsListening
    {
        get => _isListening;
        private set
        {
            if (SetAndRaise(IsListeningProperty, ref _isListening, value))
                Classes.Set("Listening", value);
        }
    }

    /// <summary>What the field shows: the hotkey, or while listening, the modifiers held so far.</summary>
    public IReadOnlyList<string> Keys
    {
        get => _keys;
        private set => SetAndRaise(KeysProperty, ref _keys, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == KeyProperty || change.Property == ModifiersProperty)
            UpdateKeys();
        else if (change.Property == IsEnabledProperty && !IsEnabled)
            StopListening();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        Focus(NavigationMethod.Pointer);
        StartListening();
        e.Handled = true;
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        StopListening();
    }

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (!IsListening)
        {
            if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Enter or Key.Space)
            {
                StartListening();
                e.Handled = true;
            }

            return;
        }

        e.Handled = true;

        if (Hotkeys.IsModifier(e.Key))
        {
            // Show the modifiers as they're held, before the key that completes the hotkey
            Keys = Hotkeys.Describe(null, e.KeyModifiers | Hotkeys.ModifierOf(e.Key));
            return;
        }

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            StopListening();
            return;
        }

        SetCurrentValue(ModifiersProperty, e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Meta));
        SetCurrentValue(KeyProperty, e.Key);
        StopListening();
    }

    private void OnKeyUpTunnel(object? sender, KeyEventArgs e)
    {
        if (!IsListening)
            return;

        e.Handled = true;

        // A modifier let go before any other key: show what's still held
        if (Hotkeys.IsModifier(e.Key))
        {
            var held = e.KeyModifiers & ~Hotkeys.ModifierOf(e.Key);
            Keys = Hotkeys.Describe(null, held);
        }
    }

    private void StartListening()
    {
        if (!IsEnabled)
            return;

        IsListening = true;
        Keys = [];
    }

    private void StopListening()
    {
        if (!IsListening)
            return;

        IsListening = false;
        UpdateKeys();
    }

    private void UpdateKeys()
    {
        if (!IsListening)
            Keys = Hotkeys.Describe(Key == Key.None ? null : Key, Modifiers);
    }
}
