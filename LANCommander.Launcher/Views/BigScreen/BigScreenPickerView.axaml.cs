using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenPickerView : UserControl, IBigScreenPageView
{
    public BigScreenPickerView()
    {
        InitializeComponent();
    }

    /// <summary>Opens on the current choice.</summary>
    public void FocusDefault()
    {
        var buttons = List.GetVisualDescendants().OfType<Button>().ToList();
        var current = buttons.FirstOrDefault(b => b.DataContext is BigScreenPickerItem { IsSelected: true }) ?? buttons.FirstOrDefault();

        BigScreenFocusHelper.Focus(current);
    }
}
