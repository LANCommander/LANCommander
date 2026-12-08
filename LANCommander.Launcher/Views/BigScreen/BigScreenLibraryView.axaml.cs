using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenLibraryView : UserControl, IBigScreenPageView
{
    public BigScreenLibraryView()
    {
        InitializeComponent();

        AddHandler(Button.ClickEvent, OnClick);
        AddHandler(GotFocusEvent, OnGotFocus);
    }

    private BigScreenLibraryViewModel? ViewModel => DataContext as BigScreenLibraryViewModel;

    public void FocusDefault()
    {
        if (ViewModel?.Focus.Game is { } game && BigScreenFocusHelper.Focus(BigScreenFocusHelper.FindCover(this, game.Id)))
            return;

        if (!BigScreenFocusHelper.Focus(BigScreenFocusHelper.FirstCover(this)))
            BigScreenShellView.FocusFirst(this);
    }

    /// <summary>A on a cover opens the game's page; the hero's buttons above play or manage it.</summary>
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
            vm.IsHeroFocused = e.Source is Button { Classes: var classes } && classes.Contains("BsHero");
    }
}
