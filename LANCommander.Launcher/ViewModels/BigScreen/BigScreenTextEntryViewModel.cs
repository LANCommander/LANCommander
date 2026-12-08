using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>Asks for a line of text on the on-screen keyboard, such as a Wi-Fi passphrase. B cancels.</summary>
public partial class BigScreenTextEntryViewModel : BigScreenPageViewModel
{
    private readonly TaskCompletionSource<string?> _result = new();
    private readonly string? _backLabel;

    public BigScreenTextEntryViewModel(BigScreenShellViewModel shell, string prompt, bool masked, string? initial = null,
        IReadOnlyList<OnScreenKeyboard.KeyboardLayout>? layouts = null) : base(shell)
    {
        Prompt = prompt;
        _backLabel = shell.CurrentPage?.StripTitle ?? shell.CurrentPage?.BackLabel;

        Keyboard = new BigScreenKeyboard(shell, initial, layouts) { IsMasked = masked };
        Keyboard.Submitted += (_, _) => Done();
        Keyboard.CloseRequested += (_, _) => Shell.GoBack();
        Keyboard.HintsChanged += (_, _) => UpdateHints();

        UpdateHints();
    }

    public override string? BackLabel => _backLabel ?? Localize(Strings.BigScreen.Hints.Back);

    public string Prompt { get; }

    public BigScreenKeyboard Keyboard { get; }

    public Task<string?> Result => _result.Task;

    private void UpdateHints() =>
        Hints.ReplaceWith(Keyboard.Hints(BackHint(Localize(Strings.BigScreen.Hints.Cancel)), Localize(Strings.BigScreen.Keyboard.Done)).ToList());

    [RelayCommand]
    private void Done()
    {
        if (_result.TrySetResult(Keyboard.Text))
            Shell.GoBack();
    }

    public override void OnHidden()
    {
        // Leaving any other way (B) is a cancel
        _result.TrySetResult(null);
    }
}
