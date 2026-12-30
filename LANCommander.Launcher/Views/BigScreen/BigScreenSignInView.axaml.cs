using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenSignInView : UserControl, IBigScreenPageView
{
    public BigScreenSignInView()
    {
        InitializeComponent();

        // The same picture from choosing a profile to typing its password
        Loaded += (_, _) => ViewBackground.ApplyKept(BackgroundImage);
    }

    private BigScreenSignInViewModel? ViewModel => DataContext as BigScreenSignInViewModel;

    /// <summary>Opens on the profile described, or on adding one when there are none.</summary>
    public void FocusDefault()
    {
        var list = ViewModel?.Shell.IsHandheld == true ? Rows : Tiles;
        var buttons = list.GetVisualDescendants().OfType<Button>().ToList();
        var target = buttons.FirstOrDefault(b => b.DataContext is LoginProfileViewModel p && p == ViewModel?.Selected)
            ?? buttons.FirstOrDefault();

        if (target == null)
        {
            BigScreenShellView.FocusFirst(this);
            return;
        }

        BigScreenFocusHelper.Focus(target);
    }

    private void Profile_GotFocus(object? sender, GotFocusEventArgs e)
    {
        if (sender is Control { DataContext: LoginProfileViewModel profile })
            ViewModel?.Focus(profile);
    }
}
