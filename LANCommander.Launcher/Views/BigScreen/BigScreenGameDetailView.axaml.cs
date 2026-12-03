using System;
using Avalonia.Controls;
using Avalonia.Threading;
using LANCommander.Launcher.ViewModels.BigScreen;

namespace LANCommander.Launcher.Views.BigScreen;

public partial class BigScreenGameDetailView : UserControl, IBigScreenPageView
{
    private BigScreenGameDetailViewModel? _viewModel;

    public BigScreenGameDetailView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel != null)
            _viewModel.TabFocusRequested -= OnTabFocusRequested;

        _viewModel = DataContext as BigScreenGameDetailViewModel;

        if (_viewModel != null)
            _viewModel.TabFocusRequested += OnTabFocusRequested;
    }

    /// <summary>The game's page opens with Play focused, as the one thing most likely wanted.</summary>
    public void FocusDefault() => BigScreenFocusHelper.Focus(PrimaryButton);

    // The shoulder buttons changed tab: scroll back to its top and keep focus on Play, so the next
    // D-pad press down goes into the new tab
    private void OnTabFocusRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => ContentScroller.Offset = default, DispatcherPriority.Loaded);
}
