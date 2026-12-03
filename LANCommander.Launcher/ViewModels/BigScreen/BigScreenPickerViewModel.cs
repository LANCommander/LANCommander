using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>One of a picker's choices.</summary>
/// <param name="Label">What it says.</param>
/// <param name="Detail">A second line, such as a device's address; null for none.</param>
public sealed record BigScreenPickerOption(string Label, string? Detail = null)
{
    public bool HasDetail => !string.IsNullOrEmpty(Detail);

    public bool IsSelected { get; init; }
}

/// <summary>
/// A list to choose one from, in place of a dropdown: a dropdown's popup is small and leaves the page,
/// where this is a page of its own with rows a D-pad can run down. A picks; B leaves it as it was.
/// </summary>
public partial class BigScreenPickerViewModel : BigScreenPageViewModel
{
    private readonly TaskCompletionSource<int?> _result = new();
    private readonly string? _backLabel;

    public BigScreenPickerViewModel(BigScreenShellViewModel shell, string title, IReadOnlyList<BigScreenPickerOption> options, string? description, string? backLabel) : base(shell)
    {
        Title = title;
        Description = description;
        Options = options.Select((o, i) => new BigScreenPickerItem(this, i, o)).ToList();
        _backLabel = backLabel;

        Hints.ReplaceWith(new List<ButtonHint>
        {
            new(GamepadButton.South, Localize(Strings.BigScreen.Hints.Select)),
            BackHint(Localize(Strings.BigScreen.Hints.Cancel)),
        });
    }

    public override string? BackLabel => _backLabel ?? Localize(Strings.BigScreen.Hints.Back);

    public string Title { get; }

    public string? Description { get; }

    public bool HasDescription => !string.IsNullOrEmpty(Description);

    public IReadOnlyList<BigScreenPickerItem> Options { get; }

    /// <summary>The index picked, or null when backed out of.</summary>
    public Task<int?> Result => _result.Task;

    internal void Pick(int index)
    {
        if (_result.TrySetResult(index))
            Shell.GoBack();
    }

    public override void OnHidden() => _result.TrySetResult(null);
}

/// <summary>A row in a picker.</summary>
public sealed partial class BigScreenPickerItem(BigScreenPickerViewModel picker, int index, BigScreenPickerOption option)
{
    public BigScreenPickerOption Option { get; } = option;

    public string Label => Option.Label;

    public string? Detail => Option.Detail;

    public bool HasDetail => Option.HasDetail;

    public bool IsSelected => Option.IsSelected;

    [RelayCommand]
    private void Pick() => picker.Pick(index);
}
