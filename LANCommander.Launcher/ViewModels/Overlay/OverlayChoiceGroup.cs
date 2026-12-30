using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LANCommander.Launcher.ViewModels.Overlay;

/// <summary>
/// A pick-one setting drawn as a row of segment buttons. The overlay has no popups to host a
/// ComboBox's drop-down in, and a row of buttons also suits a gamepad.
/// </summary>
public sealed class OverlayChoiceGroup<T> where T : notnull
{
    private readonly Action<T> _onChosen;

    public OverlayChoiceGroup(IEnumerable<(T Value, string Label)> options, Action<T> onChosen)
    {
        _onChosen = onChosen;
        Options = options.Select(o => new OverlayChoice(o.Value, o.Label, Choose)).ToList();
    }

    public IReadOnlyList<OverlayChoice> Options { get; }

    /// <summary>Shows <paramref name="value"/> as chosen without reporting it as a change.</summary>
    public void Show(T value)
    {
        foreach (var option in Options)
            option.IsSelected = EqualityComparer<T>.Default.Equals((T)option.Value, value);
    }

    private void Choose(OverlayChoice choice)
    {
        var value = (T)choice.Value;
        Show(value);
        _onChosen(value);
    }
}

/// <summary>One segment of an <see cref="OverlayChoiceGroup{T}"/>.</summary>
public sealed partial class OverlayChoice(object value, string label, Action<OverlayChoice> onChosen) : ObservableObject
{
    public object Value { get; } = value;
    public string Label { get; } = label;

    [ObservableProperty] private bool _isSelected;

    [RelayCommand]
    private void Choose() => onChosen(this);
}
