using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenSearchView : UserControl, IBigScreenPageView
{
    public BigScreenSearchView()
    {
        InitializeComponent();

        AddHandler(Button.ClickEvent, OnClick);
        AddHandler(GotFocusEvent, OnGotFocus);
    }

    private BigScreenSearchViewModel? ViewModel => DataContext as BigScreenSearchViewModel;

    public void FocusDefault() => BigScreenFocusHelper.Focus(Keyboard);

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (ViewModel is { } vm)
            vm.SubmitRequested += (_, _) => FocusResults();
    }

    /// <summary>Enter on the keyboard: to the first result, if there is one.</summary>
    private void FocusResults()
    {
        if (BigScreenFocusHelper.FirstCover(this) is { } cover)
            BigScreenFocusHelper.Focus(cover);
    }

    private void OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || BigScreenFocusHelper.CoverGame(e) is not { } game)
            return;

        vm.Shell.OpenGame(game);
        e.Handled = true;
    }

    private void OnGotFocus(object? sender, GotFocusEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;

        if (BigScreenFocusHelper.CoverGame(e) is { } game)
            vm.OnGameFocused(game);
        else
            vm.IsInResults = false;
    }
}
