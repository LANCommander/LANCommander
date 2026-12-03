using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LANCommander.Launcher.Services.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Launcher.Views.BigScreen;

/// <summary>
/// Offers the platform's own settings page for whatever the launcher can't do itself, such as pairing
/// on a platform that won't let an app pair. Hidden where there's no settings app to open.
/// </summary>
public partial class SystemSettingsHandoff : UserControl
{
    public static readonly StyledProperty<SystemSettingsPage> PageProperty =
        AvaloniaProperty.Register<SystemSettingsHandoff, SystemSettingsPage>(nameof(Page));

    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<SystemSettingsHandoff, string?>(nameof(Message));

    public static readonly DirectProperty<SystemSettingsHandoff, bool> CanOpenProperty =
        AvaloniaProperty.RegisterDirect<SystemSettingsHandoff, bool>(nameof(CanOpen), o => o.CanOpen);

    private readonly ISystemSettingsLauncher? _launcher;
    private bool _canOpen;

    public SystemSettingsHandoff()
    {
        _launcher = App.Services?.GetService<ISystemSettingsLauncher>();

        InitializeComponent();
        UpdateCanOpen();
    }

    public SystemSettingsPage Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    public string? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public bool CanOpen
    {
        get => _canOpen;
        private set => SetAndRaise(CanOpenProperty, ref _canOpen, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == PageProperty)
            UpdateCanOpen();
    }

    private void UpdateCanOpen() => CanOpen = _launcher?.CanOpen(Page) ?? false;

    private void Open_Click(object? sender, RoutedEventArgs e) => _launcher?.Open(Page);
}
