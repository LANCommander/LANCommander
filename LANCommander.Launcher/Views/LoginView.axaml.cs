using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LANCommander.Launcher.ViewModels;

namespace LANCommander.Launcher.Views;

public partial class LoginView : UserControl
{
    private LoginViewModel? _viewModel;
    private (LoginProfileViewModel?, bool, bool, bool, bool) _step;

    public LoginView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        ViewBackground.ApplyKept(BackgroundImage);

        FocusForm();
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as LoginViewModel;

        if (_viewModel != null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel == null)
            return;

        var step = (_viewModel.SelectedProfile, _viewModel.ShowProfilePassword, _viewModel.ShowUsernameField,
            _viewModel.ShowRegisterStep, _viewModel.ShowPasswordError);

        if (step.Equals(_step))
            return;

        _step = step;
        Dispatcher.UIThread.Post(FocusForm, DispatcherPriority.Loaded);
    }

    /// <summary>The first thing left to type: the password for a known account, else who.</summary>
    private void FocusForm()
    {
        if (_viewModel == null || _viewModel.IsLoading)
            return;

        if (_viewModel.ShowProfilePassword)
            ProfilePasswordTextBox.Focus();
        else if (_viewModel.ShowUsernameField)
            UsernameTextBox.Focus();
        else if (_viewModel.ShowRegisterStep)
            RegisterUsernameTextBox.Focus();
    }

    private void OtherServer_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _viewModel?.SelectOtherServerCommand.Execute(null);
        OtherServerTextBox.Focus();
    }

    private void OtherServerTextBox_GotFocus(object? sender, GotFocusEventArgs e)
    {
        if (_viewModel is { IsOtherServerSelected: false })
            _viewModel.SelectOtherServerCommand.Execute(null);
    }
}
