using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace LANCommander.Launcher.ViewModels.Overlay;

/// <summary>
/// Chat inside the in-game overlay. It is a second view onto the launcher's own
/// <see cref="ChatWindowViewModel"/>, so conversations, unread counts and typing state are shared
/// with the desktop chat window rather than loaded twice.
/// </summary>
public sealed partial class OverlayChatWindowViewModel : OverlayWindowViewModel
{
    // Whether this window told the chat it is being read, so closing only undoes its own claim
    // and never the desktop chat window's.
    private bool _claimedActive;

    public OverlayChatWindowViewModel(OverlayViewModel owner) : base(owner) { }

    public override string Title => Localize(Strings.Chat.Title);
    public override string Glyph => "ChatCircle";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAvailable))]
    [NotifyPropertyChangedFor(nameof(UnreadCount))]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    private ChatWindowViewModel? _chat;

    /// <summary>False when the launcher is offline (or not signed in), so there is no chat to show.</summary>
    public bool IsAvailable => Chat != null;

    public int UnreadCount => Chat?.TotalUnreadCount ?? 0;
    public bool HasUnread => UnreadCount > 0;

    /// <summary>Raised when the open conversation changes or gains a message, so the view can scroll down.</summary>
    public event System.EventHandler? ScrollToEndRequested;

    partial void OnChatChanged(ChatWindowViewModel? oldValue, ChatWindowViewModel? newValue)
    {
        if (oldValue != null)
            oldValue.PropertyChanged -= OnChatPropertyChanged;
        if (newValue != null)
            newValue.PropertyChanged += OnChatPropertyChanged;
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ChatWindowViewModel.TotalUnreadCount):
                OnPropertyChanged(nameof(UnreadCount));
                OnPropertyChanged(nameof(HasUnread));
                break;
            case nameof(ChatWindowViewModel.SelectedThread):
                ScrollToEndRequested?.Invoke(this, System.EventArgs.Empty);
                break;
        }
    }

    protected override void OnOpened()
    {
        if (Chat is { } chat)
        {
            _ = chat.LoadThreadsAsync();
            chat.SelectMostRecentThread();
            chat.MarkSelectedThreadRead();
        }

        UpdateReadingState();
        ScrollToEndRequested?.Invoke(this, System.EventArgs.Empty);
    }

    protected override void OnClosed() => UpdateReadingState();

    /// <summary>
    /// Tells the chat whether a conversation is on screen: open in an overlay the player is using.
    /// Messages arriving then are marked read instead of counted and notified.
    /// </summary>
    public void UpdateReadingState()
    {
        if (Chat is not { } chat)
            return;

        var reading = IsOpen && Owner.IsInteractive;

        if (reading && !_claimedActive)
        {
            _claimedActive = true;
            chat.IsWindowActive = true;
            chat.MarkSelectedThreadRead();
        }
        else if (!reading && _claimedActive)
        {
            _claimedActive = false;
            chat.IsWindowActive = false;
        }
    }

    /// <summary>Lets go of the chat when the overlay goes away.</summary>
    public void Detach()
    {
        IsOpen = false;
        UpdateReadingState();
        Chat = null;
    }
}
