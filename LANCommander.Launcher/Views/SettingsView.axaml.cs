using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using LANCommander.Launcher.Plugins.Extensions;
using LANCommander.Launcher.ViewModels;

namespace LANCommander.Launcher.Views;

public partial class SettingsView : UserControl
{
    /// <summary>Each plugin section's content, built the first time it is shown and kept after.</summary>
    private readonly Dictionary<ISettingsPageExtension, Control?> _extensionContent = new();

    private SettingsViewModel? _viewModel;

    public SettingsView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as SettingsViewModel;

        if (_viewModel != null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        ShowSelectedSection();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedSection))
            ShowSelectedSection();
    }

    /// <summary>
    /// Built-in sections show themselves by binding; a plugin's section has its content put in the
    /// shared card here. Each section starts at the top.
    /// </summary>
    private void ShowSelectedSection()
    {
        SectionScroller.Offset = Vector.Zero;

        var extension = _viewModel?.SelectedSection?.Extension;

        if (extension == null)
        {
            ExtensionHost.Content = null;
            ExtensionCard.IsVisible = false;
            return;
        }

        if (!_extensionContent.TryGetValue(extension, out var content))
        {
            try
            {
                content = extension.BuildContent();
            }
            catch
            {
                // A misbehaving plugin must not break the settings page.
                content = null;
            }

            _extensionContent[extension] = content;
        }

        ExtensionHost.Content = content;
        ExtensionCard.IsVisible = content != null;
    }
}
