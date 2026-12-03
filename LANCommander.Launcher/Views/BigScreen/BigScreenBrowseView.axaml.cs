using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LANCommander.Launcher.Controls;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenBrowseView : UserControl, IBigScreenPageView
{
    public BigScreenBrowseView()
    {
        InitializeComponent();

        AddHandler(Button.ClickEvent, OnClick);
        AddHandler(GotFocusEvent, OnGotFocus);
    }

    private BigScreenBrowseViewModel? ViewModel => DataContext as BigScreenBrowseViewModel;

    public void FocusDefault()
    {
        if (!BigScreenFocusHelper.Focus(BigScreenFocusHelper.FirstCover(this)))
            DirectionalNavigation.FocusFirstChild(Grid);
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
        if (BigScreenFocusHelper.CoverGame(e) is { } game)
            ViewModel?.OnGameFocused(game);
    }
}
