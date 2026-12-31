using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using LANCommander.Launcher.Controls;
using LANCommander.SDK.SaveSync;

namespace LANCommander.Launcher.Views;

public partial class SaveConflictOverlay : UserControl
{
    private readonly TaskCompletionSource<SaveConflictChoice> _choice = new();

    public SaveConflictOverlay()
    {
        InitializeComponent();
        ModalEscape.Enable(this, () => Close(SaveConflictChoice.Cancel));
    }

    public SaveConflictOverlay(SaveConflict conflict) : this()
    {
        MessageText.Text = $"The saves for {conflict.GameTitle} on this computer and on the server are different.";
        LocalText.Text = Describe(conflict.Local);
        ServerText.Text = $"{Describe(conflict.Server)}\nUploaded {Format(conflict.ServerUploadedOn)}";
    }

    /// <summary>The same comparison, opened by the player from the game page.</summary>
    public SaveConflictOverlay(CloudSaveStatus status) : this()
    {
        var hasLocal = status.Local is { IsEmpty: false };
        var hasServer = status.Server != null;
        var differs = status.State != CloudSaveState.UpToDate;

        TitleBar.Title = "Cloud save";
        MessageText.Text = status.State switch
        {
            CloudSaveState.UpToDate => $"The saves for {status.GameTitle} match.",
            CloudSaveState.NoSaves => $"There are no saves for {status.GameTitle} yet.",
            CloudSaveState.OtherProfile => $"The save on this computer for {status.GameTitle} belongs to another profile.",
            CloudSaveState.NotUploaded => $"This computer has changes to {status.GameTitle} that aren't on the server.",
            CloudSaveState.NewerInCloud => $"The server has a different save for {status.GameTitle}.",
            _ => $"The saves for {status.GameTitle} on this computer and on the server are different.",
        };
        LocalText.Text = hasLocal ? Describe(status.Local!) : "No save";
        ServerText.Text = hasServer
            ? $"{Describe(status.Server!)}\nUploaded {Format(status.ServerUploadedOn!.Value)}"
            : "No save";

        LocalButton.IsVisible = hasLocal && differs && status.State != CloudSaveState.OtherProfile;
        ServerButton.IsVisible = hasServer && differs;
        HintText.IsVisible = ServerButton.IsVisible;
        CancelButton.Content = "Close";
    }

    private static string Describe(SaveSummary save) =>
        $"Last played {(save.LastModified is { } time ? Format(time) : "unknown")}\n" +
        $"{save.FileCount} file(s), {save.Size / 1024.0:N1} KB";

    // Save times are UTC
    private static string Format(DateTime time) =>
        DateTime.SpecifyKind(time, DateTimeKind.Utc).ToLocalTime().ToString("g");

    private void Local_Click(object? sender, RoutedEventArgs e) => Close(SaveConflictChoice.KeepLocal);
    private void Server_Click(object? sender, RoutedEventArgs e) => Close(SaveConflictChoice.KeepServer);
    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(SaveConflictChoice.Cancel);
    private void TitleBar_CloseRequested(object? sender, EventArgs e) => Close(SaveConflictChoice.Cancel);

    private void Close(SaveConflictChoice choice)
    {
        OverlayLayer.GetOverlayLayer(this)?.Children.Remove(this);
        _choice.TrySetResult(choice);
    }

    public static Task<SaveConflictChoice> ShowAsync(SaveConflict conflict) =>
        ShowAsync(() => new SaveConflictOverlay(conflict));

    public static Task<SaveConflictChoice> ShowAsync(CloudSaveStatus status) =>
        ShowAsync(() => new SaveConflictOverlay(status));

    private static async Task<SaveConflictChoice> ShowAsync(Func<SaveConflictOverlay> create)
    {
        SaveConflictOverlay? overlay = null;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            overlay = create();
            overlay.HorizontalAlignment = HorizontalAlignment.Stretch;
            overlay.VerticalAlignment = VerticalAlignment.Stretch;

            var window = (Application.Current?.ApplicationLifetime
                as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            var layer = OverlayLayer.GetOverlayLayer(window);

            if (layer is null)
            {
                overlay._choice.TrySetResult(SaveConflictChoice.Cancel);
                return;
            }

            overlay.Bind(WidthProperty, new Binding("Bounds.Width") { Source = layer });
            overlay.Bind(HeightProperty, new Binding("Bounds.Height") { Source = layer });
            layer.Children.Add(overlay);
        });

        return await overlay!._choice.Task;
    }
}
