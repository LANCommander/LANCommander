using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Input;

namespace LANCommander.Launcher.ViewModels.BigScreen;

/// <summary>The install queue, as a list a gamepad can work through: what's installing, what's waiting, what finished.</summary>
public partial class BigScreenDownloadsViewModel : BigScreenPageViewModel
{
    public BigScreenDownloadsViewModel(BigScreenShellViewModel shell) : base(shell)
    {
        Queue = shell.Desktop.DownloadQueue;
        Queue.PropertyChanged += OnQueuePropertyChanged;
    }

    public override BigScreenTab? Tab => BigScreenTab.Downloads;

    public DownloadQueueViewModel Queue { get; }

    public ObservableCollection<InstallQueueItemViewModel> Items => Queue.QueueItems;

    [ObservableProperty]
    private InstallQueueItemViewModel? _focusedItem;

    partial void OnFocusedItemChanged(InstallQueueItemViewModel? value) => UpdateHints();

    public override void OnShown() => UpdateHints();

    /// <summary>A on a finished install plays it; on anything else it does nothing.</summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task ActivateAsync(InstallQueueItemViewModel? item)
    {
        if (item is { IsCompleted: true })
            await Queue.PlayCommand.ExecuteAsync(item);
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task CancelFocusedAsync()
    {
        if (FocusedItem is { IsCompleted: false, IsFailed: false } item)
            await Queue.CancelCommand.ExecuteAsync(item);
        else if (FocusedItem != null)
            Queue.RemoveCommand.Execute(FocusedItem);
    }

    [RelayCommand]
    private void ClearFinished() => Queue.ClearCompletedCommand.Execute(null);

    private void UpdateHints()
    {
        var hints = new List<ButtonHint>();

        if (FocusedItem is { IsCompleted: true })
            hints.Add(new ButtonHint(GamepadButton.South, Localize(Strings.BigScreen.Actions.Play)));

        if (FocusedItem != null)
            hints.Add(new ButtonHint(GamepadButton.West,
                FocusedItem.IsCompleted || FocusedItem.IsFailed ? Localize(Strings.BigScreen.Downloads.Remove) : Localize(Strings.BigScreen.Downloads.Cancel),
                CancelFocusedCommand));

        if (Queue.HasFinishedItems)
            hints.Add(new ButtonHint(GamepadButton.North, Localize(Strings.BigScreen.Downloads.ClearFinished), ClearFinishedCommand));

        hints.Add(Shell.TabHint);

        Hints.ReplaceWith(hints);
    }

    private void OnQueuePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadQueueViewModel.HasFinishedItems) or nameof(DownloadQueueViewModel.HasItems))
        {
            OnPropertyChanged(nameof(Items));
            UpdateHints();
        }
    }
}
