using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LANCommander.Launcher.Helpers;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.ViewModels.Components;
using LANCommander.Launcher.Services;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.ViewModels;

public partial class GameDetailViewModel : ViewModelBase
{
    /// <summary>
    /// In-memory cache of carousel media metadata per game, so skeletons can be shown
    /// immediately on repeat visits without waiting for the API.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, List<CachedMediaEntry>> _mediaCache = new();

    private record CachedMediaEntry(MediaType Type, string? MimeType);

    private readonly IServiceProvider _serviceProvider;
    private readonly INavigationService _navigationService;
    private readonly ILogger<GameDetailViewModel> _logger;

    // Reopening a game (or opening another) while a previous load is still awaiting would let the
    // stale load append its tools/media into the new game's lists; stale loads bail on mismatch
    private int _loadVersion;

    [ObservableProperty]
    private Guid _id;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    /// <summary>
    /// Free-form notes authored on the server. Rendered as markdown beneath the media carousel.
    /// </summary>
    [ObservableProperty]
    private string _notes = string.Empty;

    [ObservableProperty]
    private string? _coverPath;

    [ObservableProperty]
    private string? _coverMimeType;

    [ObservableProperty]
    private string? _logoPath;

    [ObservableProperty]
    private string? _backgroundPath;

    [ObservableProperty]
    private string? _iconPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReleasedText))]
    private DateTime _releasedOn;

    /// <summary>ISO date for the Details card; empty when the server has no release date.</summary>
    public string ReleasedText => ReleasedOn.Year > 1 ? ReleasedOn.ToString("yyyy-MM-dd") : string.Empty;

    [ObservableProperty]
    private string _releaseYear = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlayerInfo))]
    private bool _singleplayer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GenreList))]
    private string _genres = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeveloperList))]
    private string _developers = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PublisherList))]
    private string _publishers = string.Empty;

    [ObservableProperty]
    private string _platforms = string.Empty;

    [ObservableProperty]
    private string _multiplayerModes = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TagList))]
    [NotifyPropertyChangedFor(nameof(VisibleTagList))]
    [NotifyPropertyChangedFor(nameof(HasTags))]
    [NotifyPropertyChangedFor(nameof(HasMoreTags))]
    [NotifyPropertyChangedFor(nameof(ShowMoreTagsLabel))]
    private string _tags = string.Empty;

    // ── Tag chips (under the description), expand/collapse ───────────────────
    // Genres are listed in the Details card instead, alongside developer and publisher.

    private const int TagsVisibleLimit = 8;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleTagList))]
    [NotifyPropertyChangedFor(nameof(HasMoreTags))]
    [NotifyPropertyChangedFor(nameof(ShowMoreTagsLabel))]
    private bool _tagsExpanded;

    public IEnumerable<string> VisibleTagList =>
        TagsExpanded || !HasMoreTags ? TagList : TagList.Take(TagsVisibleLimit);

    public bool HasTags      => TagList.Any();

    /// <summary>Only collapse when it hides a few tags; "+1 more" costs as much room as the tag.</summary>
    public bool HasMoreTags  => TagList.Count() > TagsVisibleLimit + 2;
    public string ShowMoreTagsLabel =>
        TagsExpanded ? Localize(Strings.Game.Tags.ShowLess) : Localize(Strings.Game.Tags.ShowMore, TagList.Count() - TagsVisibleLimit);

    [RelayCommand]
    private void ToggleTagsExpanded() => TagsExpanded = !TagsExpanded;

    // ── Screenshots / videos ──────────────────────���────────────────────────���──

    public ObservableCollection<GameMediaItemViewModel> MediaItems { get; } = new();

    public bool HasMedia => MediaItems.Count > 0;

    // ── Tools ─────────────────────────────────────────────────────────────────

    public ObservableCollection<ToolItemViewModel> Tools { get; } = new();

    public bool HasTools => Tools.Count > 0;

    // Issues reported against this game, in the server's order (pinned, then open, newest first)
    public ObservableCollection<IssueItemViewModel> Issues { get; } = new();

    /// <summary>The Issues tab is only shown when there is at least one issue.</summary>
    public bool HasIssues => Issues.Count > 0;

    // ── Servers ───────────────────────────────────────────────────────────────

    /// <summary>The game's servers that are running, or that start when someone plays.</summary>
    public ObservableCollection<GameServerItemViewModel> Servers { get; } = new();

    /// <summary>The Servers tab is only shown when there is at least one server.</summary>
    public bool HasServers => Servers.Count > 0;

    // ── Multiplayer modes ─────────────────────────────────────────────────────

    public ObservableCollection<string> MultiplayerModeDetails { get; } = new();

    // ── Other ─────────────────────────���───────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackLabel))]
    private bool _fromLibrary;

    public string BackLabel => FromLibrary ? Localize(Strings.Game.BackTo.Library) : Localize(Strings.Game.BackTo.Depot);

    /// <summary>Players row of the Details card: one line per mode, e.g. "Single-player" and "2–24 LAN".</summary>
    [ObservableProperty]
    private string _playersText = string.Empty;

    /// <summary>Total size of the install folder; filled in the background once the game is known to be installed.</summary>
    [ObservableProperty]
    private string _sizeOnDiskText = string.Empty;

    private string? _measuredDirectory;

    // Split list properties for chip rendering
    public IEnumerable<string> GenreList     => SplitCsv(Genres);
    public IEnumerable<string> DeveloperList => SplitCsv(Developers);
    public IEnumerable<string> PublisherList => SplitCsv(Publishers);
    public IEnumerable<string> TagList       => SplitCsv(Tags);

    private static IEnumerable<string> SplitCsv(string csv) =>
        csv.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlayerInfo))]
    private bool _hasMultiplayer;

    public bool HasPlayerInfo => Singleplayer || HasMultiplayer;

    /// <summary>The shown game's screenshots and videos are still loading. Only that load clears it; an abandoned one doesn't.</summary>
    [ObservableProperty]
    private bool _isLoadingMedia;

    /// <summary>Loads one screenshot into the carousel; tests replace it.</summary>
    internal Func<int, int, SDK.Models.Media, Task>? LoadScreenshot { get; set; }

    internal int LoadVersion => _loadVersion;

    private bool _isOfflineMode;
    public bool IsOfflineMode
    {
        get => _isOfflineMode;
        set
        {
            if (SetProperty(ref _isOfflineMode, value))
            {
                ActionBar.IsOfflineMode = value;
            }
        }
    }

    // Action bar component
    public GameActionBarViewModel ActionBar { get; }

    public event EventHandler? LibraryChanged;
    public event EventHandler? InstallRequested;
    public event EventHandler<string>? SearchRequested;

    public GameDetailViewModel(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<GameDetailViewModel>>();
        _navigationService = serviceProvider.GetRequiredService<INavigationService>();
        
        // Create action bar and wire up events
        ActionBar = new GameActionBarViewModel(serviceProvider);
        ActionBar.LibraryChanged += (_, _) => LibraryChanged?.Invoke(this, EventArgs.Empty);
        ActionBar.InstallRequested += (_, _) => InstallRequested?.Invoke(this, EventArgs.Empty);
        ActionBar.IssueReported += (_, _) => _ = LoadIssuesAsync(Id, _loadVersion);

        // Install, uninstall and move all change the folder; re-measure whenever it does.
        ActionBar.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(GameActionBarViewModel.InstallDirectory) or nameof(GameActionBarViewModel.IsInstalled))
                _ = MeasureInstallSizeAsync();

            if (e.PropertyName is nameof(GameActionBarViewModel.Actions) or nameof(GameActionBarViewModel.SecondaryActions)
                or nameof(GameActionBarViewModel.ConfigActions) or nameof(GameActionBarViewModel.JoinActions))
                WatchActionLists();
        };

        WatchActionLists();
    }

    private readonly List<ObservableCollection<GameActionViewModel>> _watchedActionLists = new();

    /// <summary>
    /// Each server's Connect button runs one of the game's actions, which the action bar reloads
    /// whenever the install changes. Follows the lists themselves too, in case they're replaced.
    /// </summary>
    private void WatchActionLists()
    {
        foreach (var list in _watchedActionLists)
            list.CollectionChanged -= OnActionListChanged;

        _watchedActionLists.Clear();
        _watchedActionLists.AddRange([ActionBar.Actions, ActionBar.SecondaryActions, ActionBar.ConfigActions, ActionBar.JoinActions]);

        foreach (var list in _watchedActionLists)
            list.CollectionChanged += OnActionListChanged;

        UpdateServerConnectActions();
    }

    private void OnActionListChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => UpdateServerConnectActions();

    /// <summary>
    /// Sums the install folder off the UI thread. Large installs can take a moment, so the row
    /// stays empty until the figure is ready rather than blocking the page.
    /// </summary>
    private async Task MeasureInstallSizeAsync()
    {
        var directory = ActionBar.IsInstalled ? ActionBar.InstallDirectory : null;

        if (directory == _measuredDirectory)
            return;

        _measuredDirectory = directory;
        SizeOnDiskText = string.Empty;

        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return;

        try
        {
            var bytes = await Task.Run(() => new DirectoryInfo(directory)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Sum(f => f.Length));

            // A newer measurement started while this one ran; let it win.
            if (directory == _measuredDirectory)
                SizeOnDiskText = ByteSizeLib.ByteSize.FromBytes(bytes).ToString("0.##");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not measure install size for {GameId} at {Directory}", Id, directory);
        }
    }

    /// <summary>
    /// Refreshes the install status from the database.
    /// Called after an installation completes.
    /// </summary>
    public async Task RefreshInstallStatusAsync()
    {
        if (Id == Guid.Empty)
            return;
        
        await ActionBar.RefreshAsync();
    }

    /// <summary>
    /// Load game from server API (SDK.Models.Game)
    /// Used when selecting from the depot/all games list.
    /// Loads essential media (cover, logo, background, icon) and metadata inline,
    /// then loads screenshots/videos in the background so the UI is not blocked.
    /// </summary>
    public async Task LoadGameAsync(SDK.Models.Game game)
    {
        var version = ++_loadVersion;

        // Until this game's carousel starts; the previous game's load no longer clears it
        IsLoadingMedia = false;

        Id = game.Id;
        Title = game.Title ?? Localize(Strings.Game.Unknown);
        Description = game.Description ?? string.Empty;
        Notes = game.Notes ?? string.Empty;
        ReleasedOn = game.ReleasedOn;
        ReleaseYear = game.ReleasedOn.Year > 1 ? game.ReleasedOn.Year.ToString() : Localize(Strings.Game.Unknown);
        Singleplayer = game.Singleplayer;

        // Reset media paths while loading
        CoverPath = null;
        CoverMimeType = null;
        LogoPath = null;
        BackgroundPath = null;
        IconPath = null;

        // Collections
        Genres = game.Genres != null
            ? string.Join(", ", game.Genres.Select(g => g.Name))
            : string.Empty;

        Developers = game.Developers != null
            ? string.Join(", ", game.Developers.Select(d => d.Name))
            : string.Empty;

        Publishers = game.Publishers != null
            ? string.Join(", ", game.Publishers.Select(p => p.Name))
            : string.Empty;

        Platforms = game.Platforms != null
            ? string.Join(", ", game.Platforms.Select(p => p.Name))
            : string.Empty;

        Tags = game.Tags != null
            ? string.Join(", ", game.Tags.Select(t => t.Name))
            : string.Empty;

        // Multiplayer info
        HasMultiplayer = game.MultiplayerModes != null && game.MultiplayerModes.Any();
        MultiplayerModeDetails.Clear();
        
        if (HasMultiplayer)
        {
            var modes = game.MultiplayerModes!
                .Select(m => m.Type.ToString())
                .Distinct();
            MultiplayerModes = string.Join(", ", modes);
            
            foreach (var mode in game.MultiplayerModes!)
                MultiplayerModeDetails.Add(FormatMultiplayerMode(mode));
        }
        else
            MultiplayerModes = string.Empty;

        var playerLines = new List<string>();

        if (game.Singleplayer)
            playerLines.Add(Localize(Strings.Game.Players.SinglePlayer));

        foreach (var mode in game.MultiplayerModes ?? [])
            playerLines.Add(FormatPlayerCount(mode.Type, mode.MinPlayers, mode.MaxPlayers));

        PlayersText = string.Join("\n", playerLines.Distinct());

        // Issues load alongside everything else; the tab appears once any arrive
        Issues.Clear();
        OnPropertyChanged(nameof(HasIssues));
        _ = LoadIssuesAsync(game.Id, version);

        Servers.Clear();
        OnPropertyChanged(nameof(HasServers));
        _ = LoadServersAsync(game.Id, version);

        // Tools
        Tools.Clear();
        await LoadToolsAsync(game, version);
        OnPropertyChanged(nameof(HasTools));

        if (version != _loadVersion)
            return;

        // Reset media items and tag state while we re-load
        ClearMediaItems();
        TagsExpanded = false;

        // Determine carousel media entries and populate skeletons immediately.
        // Use the game's media list if available, otherwise fall back to cache.
        var carouselMediaEntries = game.Media?
            .Where(m => m.Type == MediaType.Screenshot || m.Type == MediaType.Video)
            .ToList();

        if (carouselMediaEntries == null || carouselMediaEntries.Count == 0)
        {
            // Try cached metadata from a previous visit
            if (_mediaCache.TryGetValue(game.Id, out var cached))
                foreach (var _ in cached)
                    MediaItems.Add(new GameMediaItemViewModel { IsSkeleton = true });
        }
        else
        {
            // Cache the media metadata for future visits
            _mediaCache[game.Id] = carouselMediaEntries
                .Select(m => new CachedMediaEntry(m.Type, m.MimeType))
                .ToList();

            // Add skeleton placeholders so the carousel renders immediately
            foreach (var _ in carouselMediaEntries)
                MediaItems.Add(new GameMediaItemViewModel { IsSkeleton = true });
        }

        OnPropertyChanged(nameof(HasMedia));

        // Load action bar state
        await ActionBar.LoadFromSdkGameAsync(game);

        if (version != _loadVersion)
            return;

        _ = MeasureInstallSizeAsync();

        if (game.Media != null && game.Media.Any())
        {
            // Start loading screenshots/videos in the background immediately so videos
            // begin streaming without waiting on the essential media downloads below.
            _ = LoadCarouselMediaAsync(game, version);

            // Load essential media (cover, logo, background, icon) — needed for page layout
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var mediaClient = scope.ServiceProvider.GetRequiredService<MediaClient>();

                CoverPath      = ResolveEssentialMediaPath(game.Media, MediaType.Cover,      mediaClient);
                CoverMimeType  = game.Media.FirstOrDefault(m => m.Type == MediaType.Cover)?.MimeType;
                LogoPath       = ResolveEssentialMediaPath(game.Media, MediaType.Logo,       mediaClient);
                BackgroundPath = ResolveEssentialMediaPath(game.Media, MediaType.Background, mediaClient);
                IconPath       = ResolveEssentialMediaPath(game.Media, MediaType.Icon,       mediaClient);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load essential media for game {GameId}", game.Id);
            }
        }
    }

    /// <summary>
    /// Loads screenshots and videos into the media carousel in the background.
    /// Videos are set up immediately so they begin streaming right away; screenshots
    /// are downloaded/decoded concurrently and pop in as each one finishes, so no item
    /// blocks the others.
    /// </summary>
    internal async Task LoadCarouselMediaAsync(SDK.Models.Game game, int version)
    {
        if (game.Media == null)
            return;

        var carouselMedia = game.Media.Where(m =>
            m.Type == MediaType.Screenshot || m.Type == MediaType.Video).ToList();

        if (!carouselMedia.Any())
            return;

        IsLoadingMedia = true;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            // Always registered in the app; tests that replace LoadScreenshot have none
            var mediaClient = scope.ServiceProvider.GetService<MediaClient>()!;

            var screenshotTasks = new List<Task>();

            for (var i = 0; i < carouselMedia.Count; i++)
            {
                var index = i;
                var media = carouselMedia[i];

                if (media.Type == MediaType.Video)
                {
                    // Videos only need a stream URL — set them immediately so they don't
                    // wait behind screenshot downloads.
                    ReplaceMediaItem(version, index, new GameMediaItemViewModel
                    {
                        IsVideo  = true,
                        Name     = media.Name ?? string.Empty,
                        MimeType = media.MimeType ?? string.Empty,
                        Path     = mediaClient.GetAbsoluteStreamUrl(media)
                    });
                }
                else
                {
                    screenshotTasks.Add(LoadScreenshot != null
                        ? LoadScreenshot(version, index, media)
                        : LoadScreenshotAsync(version, index, media, mediaClient));
                }
            }

            await Task.WhenAll(screenshotTasks);

            if (version != _loadVersion)
                return;

            // Remove any remaining skeletons (e.g. if some items failed to load)
            for (var i = MediaItems.Count - 1; i >= 0; i--)
            {
                if (MediaItems[i].IsSkeleton)
                    MediaItems.RemoveAt(i);
            }

            OnPropertyChanged(nameof(HasMedia));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load carousel media for game {GameId}", game.Id);
        }
        finally
        {
            // A newer load or a release owns the flag now
            if (version == _loadVersion)
                IsLoadingMedia = false;
        }
    }

    /// <summary>
    /// Downloads (if needed) and decodes a single screenshot, then swaps it into the
    /// carousel in place of its skeleton. Runs concurrently with other screenshots.
    /// </summary>
    private async Task LoadScreenshotAsync(int version, int index, SDK.Models.Media media, MediaClient mediaClient)
    {
        try
        {
            var localPath = mediaClient.GetLocalPath(media);

            if (!File.Exists(localPath))
            {
                var fileInfo = await mediaClient.DownloadAsync(media, localPath);
                localPath = fileInfo.FullName;
            }

            // Decode downscaled to the carousel slot (384 logical px) at the display's scaling,
            // without holding the full-resolution source in memory.
            // The lightbox loads the full-res image from Path when it needs it.
            var decodeWidth = DisplayScaling.ToPixels(384);
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(localPath);
                return Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.HighQuality);
            });

            ReplaceMediaItem(version, index, new GameMediaItemViewModel
            {
                IsVideo     = false,
                Name        = media.Name ?? string.Empty,
                MimeType    = media.MimeType ?? string.Empty,
                Path        = localPath,
                ImageSource = bitmap
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load media {MediaId} from server", media.Id);
        }
    }

    /// <summary>
    /// Replaces the skeleton at <paramref name="index"/> with the loaded item, or appends
    /// it if the index no longer points at a skeleton. Always invoked on the UI thread via
    /// awaited continuations, so collection access is serialized.
    /// </summary>
    private void ReplaceMediaItem(int version, int index, GameMediaItemViewModel item)
    {
        // A newer load (or a release) superseded this one; its screenshot was decoded for nothing
        if (version != _loadVersion)
        {
            DisposeImage(item);
            return;
        }

        if (index < MediaItems.Count && MediaItems[index].IsSkeleton)
            MediaItems[index] = item;
        else
            MediaItems.Add(item);

        OnPropertyChanged(nameof(HasMedia));
    }

    /// <summary>Compact form for the Details card: "2–24 LAN", "up to 8 Online", or just "LAN".</summary>
    private static string FormatPlayerCount(SDK.Enums.MultiplayerType type, int minPlayers, int maxPlayers)
    {
        var typeLabel = type switch
        {
            SDK.Enums.MultiplayerType.Local => Localize(Strings.Common.MultiplayerModes.Local),
            SDK.Enums.MultiplayerType.LAN => Localize(Strings.Common.MultiplayerModes.Lan),
            SDK.Enums.MultiplayerType.Online => Localize(Strings.Common.MultiplayerModes.Online),
            _ => type.ToString()
        };

        if (maxPlayers <= 0)
            return typeLabel;

        return minPlayers > 1 && minPlayers < maxPlayers
            ? Localize(Strings.Game.Players.Range, minPlayers, maxPlayers, typeLabel)
            : Localize(Strings.Game.Players.UpTo, maxPlayers, typeLabel);
    }

    private static string FormatMultiplayerMode(Data.Models.MultiplayerMode mode) =>
        FormatMultiplayerMode(mode.Type, mode.MinPlayers, mode.MaxPlayers);

    private static string FormatMultiplayerMode(SDK.Models.MultiplayerMode mode) =>
        FormatMultiplayerMode(mode.Type, mode.MinPlayers, mode.MaxPlayers);

    private static string FormatMultiplayerMode(SDK.Enums.MultiplayerType type, int minPlayers, int maxPlayers)
    {
        var typeLabel = type switch
        {
            SDK.Enums.MultiplayerType.Local  => Localize(Strings.Game.Multiplayer.Local),
            SDK.Enums.MultiplayerType.LAN    => Localize(Strings.Game.Multiplayer.Lan),
            SDK.Enums.MultiplayerType.Online => Localize(Strings.Game.Multiplayer.Online),
            _                                => type.ToString()
        };

        if (maxPlayers > 0)
        {
            var range = minPlayers > 1 && minPlayers < maxPlayers
                ? Localize(Strings.Game.Multiplayer.PlayersRange, minPlayers, maxPlayers)
                : Localize(Strings.Game.Multiplayer.PlayersUpTo, maxPlayers);
            return $"{typeLabel} · {range}";
        }

        return typeLabel;
    }

    // Resolves an essential asset (cover/logo/background/icon) to a local path when the import has
    // already cached it, otherwise a server stream URL so it renders instantly without blocking on a
    // download. The background import still caches these to disk for offline use.
    private static string? ResolveEssentialMediaPath(System.Collections.Generic.IEnumerable<SDK.Models.Media> mediaCollection, MediaType type, MediaClient mediaClient)
        => MediaSourceResolver.Resolve(mediaCollection.FirstOrDefault(m => m.Type == type), mediaClient);

    private async Task LoadToolsAsync(SDK.Models.Game game, int version)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();
            var toolService = scope.ServiceProvider.GetRequiredService<LANCommander.Launcher.Services.ToolService>();

            var tools = game.Tools;

            if (tools == null || !tools.Any())
            {
                tools = await gameClient.GetToolsAsync(game.Id);
            }

            if (tools != null)
            {
                var items = new List<ToolItemViewModel>();

                foreach (var tool in tools)
                {
                    var isInstalled = await toolService.IsToolInstalledForGameAsync(game.Id, tool.Id);
                    items.Add(new ToolItemViewModel(tool, isInstalled));
                }

                if (version != _loadVersion)
                    return;

                foreach (var item in items)
                    Tools.Add(item);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load tools for game {GameId}", game.Id);
        }
    }

    private async Task LoadIssuesAsync(Guid gameId, int version)
    {
        if (IsOfflineMode)
            return;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var issueClient = scope.ServiceProvider.GetRequiredService<IssueClient>();

            var issues = (await issueClient.GetForGameAsync(gameId))
                .Select(i => new IssueItemViewModel(i, OpenIssueAttachmentAsync))
                .ToList();

            if (version != _loadVersion)
                return;

            Issues.Clear();

            foreach (var issue in issues)
                Issues.Add(issue);

            OnPropertyChanged(nameof(HasIssues));
        }
        catch (Exception ex)
        {
            // Older servers don't have the endpoint; the tab just stays hidden
            _logger.LogWarning(ex, "Failed to load issues for game {GameId}", gameId);
        }
    }

    /// <summary>Reloads the server list, since a server's status changes while the page is open.</summary>
    public Task RefreshServersAsync() => Id == Guid.Empty ? Task.CompletedTask : LoadServersAsync(Id, _loadVersion);

    private async Task LoadServersAsync(Guid gameId, int version)
    {
        if (IsOfflineMode)
            return;

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameClient = scope.ServiceProvider.GetRequiredService<GameClient>();

            var servers = (await gameClient.GetServersAsync(gameId) ?? [])
                .Select(s => new GameServerItemViewModel(s, ConnectToServerAsync))
                .ToList();

            if (version != _loadVersion)
                return;

            Servers.Clear();

            foreach (var server in servers)
                Servers.Add(server);

            UpdateServerConnectActions();
            OnPropertyChanged(nameof(HasServers));
        }
        catch (Exception ex)
        {
            // Older servers don't have the endpoint; the tab just stays hidden
            _logger.LogWarning(ex, "Failed to load servers for game {GameId}", gameId);
        }
    }

    /// <summary>
    /// Gives each server what its Connect button runs: the server's own primary action, else the
    /// installed game's Join action pointed at the server. The server stamps its id on the actions
    /// it owns.
    /// </summary>
    private void UpdateServerConnectActions()
    {
        var actions = ActionBar.Actions
            .Concat(ActionBar.SecondaryActions)
            .Concat(ActionBar.ConfigActions)
            .Concat(ActionBar.JoinActions)
            .Select(a => a.Action)
            .ToList();

        foreach (var server in Servers)
            server.ConnectAction = ServerConnectActions.Resolve(server.Id, server.Host, server.Port, actions);
    }

    private Task ConnectToServerAsync(SDK.Models.Manifest.Action action) => ActionBar.RunActionAsync(action);

    /// <summary>
    /// Downloads an issue attachment to the temp folder, then shows images in the lightbox and opens
    /// anything else with the system's default app.
    /// </summary>
    private async Task OpenIssueAttachmentAsync(IssueAttachmentItemViewModel attachment)
    {
        // The server only accepts these types, but the name comes back from it, so check again
        // before handing the file to the shell
        if (!SDK.Helpers.IssueAttachmentRules.IsAllowed(attachment.FileName))
        {
            await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Issues.Attachment.OpenFailed), Localize(Strings.Game.Issues.Attachment.TypeNotAllowed, attachment.FileName));
            return;
        }

        try
        {
            var path = Path.Combine(Path.GetTempPath(), "LANCommander", "IssueAttachments",
                attachment.Id.ToString("N"), Path.GetFileName(attachment.FileName));

            if (!File.Exists(path))
            {
                using var scope = _serviceProvider.CreateScope();
                var issueClient = scope.ServiceProvider.GetRequiredService<IssueClient>();

                // Download beside the final name so a failed transfer never leaves a partial file there
                var partial = path + ".part";

                await issueClient.DownloadAttachmentAsync(attachment.Id, partial);
                File.Move(partial, path, overwrite: true);
            }

            if (attachment.IsImage)
            {
                Views.LightboxOverlay.ShowOverlay(
                    [new LightboxItem { Type = LightboxItemType.Image, Path = path, Title = attachment.FileName }],
                    title: Title);
            }
            else
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open issue attachment {AttachmentId}", attachment.Id);
            await Views.AlertOverlay.ShowAsync(Localize(Strings.Game.Issues.Attachment.OpenFailed), ex.Message);
        }
    }

    /// <summary>
    /// Lets go of the page's screenshots once it's off screen and nothing can navigate back to it.
    /// Loads still in flight are abandoned; the page is loaded again before it's next shown.
    /// </summary>
    public void ReleaseMedia()
    {
        _loadVersion++;
        IsLoadingMedia = false;
        ClearMediaItems();
    }

    /// <summary>
    /// Empties the media strip, disposing the screenshots decoded for it. They're native (Skia)
    /// memory the GC barely sees, so waiting for finalizers lets them pile up as games are browsed.
    /// </summary>
    private void ClearMediaItems()
    {
        var items = MediaItems.ToList();

        MediaItems.Clear();
        OnPropertyChanged(nameof(HasMedia));

        foreach (var item in items)
            DisposeImage(item);
    }

    private static void DisposeImage(GameMediaItemViewModel item)
    {
        var image = item.ImageSource;

        // Unbind first so nothing still showing the item draws a disposed bitmap
        item.ImageSource = null;
        image?.Dispose();
    }

    [RelayCommand]
    private void GoBack()
    {
        ActionBar.StopRunningCheck();

        _navigationService.GoBack();
    }

    [RelayCommand]
    private void SearchFor(string term)
    {
        if (!string.IsNullOrWhiteSpace(term))
            SearchRequested?.Invoke(this, term);
    }
}

/// <summary>
/// ViewModel for a tool associated with a game.
/// </summary>
public partial class ToolItemViewModel : ViewModelBase
{
    public Guid Id { get; }
    public string Name { get; }
    public bool IsInstalled { get; }

    public ToolItemViewModel(SDK.Models.Tool tool, bool isInstalled)
    {
        Id = tool.Id;
        Name = tool.Name ?? Localize(Strings.Game.Tools.Unknown);
        IsInstalled = isInstalled;
    }
}

/// <summary>
/// One server on the game details Servers tab, with a Connect button when the installed game has
/// an action for it.
/// </summary>
public partial class GameServerItemViewModel : ViewModelBase
{
    private readonly Func<SDK.Models.Manifest.Action, Task>? _connect;

    public Guid Id { get; }
    public string Name { get; }
    public string Host { get; }
    public int Port { get; }

    /// <summary>"host:port", just the host, or empty when the server doesn't say where it is.</summary>
    public string Address { get; }
    public bool HasAddress => !string.IsNullOrEmpty(Address);

    public bool IsRunning { get; }
    public string StatusText { get; }

    /// <summary>The installed game's action that joins this server, if any.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private SDK.Models.Manifest.Action? _connectAction;

    public bool CanConnect => ConnectAction != null;

    public GameServerItemViewModel(SDK.Models.GameServer server, Func<SDK.Models.Manifest.Action, Task>? connect)
    {
        _connect = connect;

        Id = server.Id;
        Name = string.IsNullOrWhiteSpace(server.Name) ? Localize(Strings.Game.Servers.Unnamed) : server.Name;
        Host = server.Host ?? string.Empty;
        Port = server.Port;

        Address = string.IsNullOrWhiteSpace(server.Host)
            ? string.Empty
            : server.Port > 0 ? $"{server.Host}:{server.Port}" : server.Host;

        IsRunning = server.Status == SDK.Models.GameServerStatus.Running;

        StatusText = server.Status switch
        {
            SDK.Models.GameServerStatus.Running  => Localize(Strings.Game.State.Running),
            SDK.Models.GameServerStatus.Starting => Localize(Strings.Game.Actions.Starting),
            _ when server.StartsOnPlayerActivity => Localize(Strings.Game.Servers.StartsOnPlayerActivity),
            _                                    => Localize(Strings.Game.Servers.Stopped),
        };
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task ConnectAsync() =>
        ConnectAction != null && _connect != null ? _connect(ConnectAction) : Task.CompletedTask;
}

/// <summary>
/// One issue on the game details Issues tab.
/// </summary>
public class IssueItemViewModel
{
    public Guid Id { get; }
    public string Title { get; }
    public string Description { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool IsPinned { get; }
    public bool IsResolved { get; }
    public string StatusText => IsResolved ? Localize(Strings.Game.Issues.Resolved) : Localize(Strings.Game.Issues.Unresolved);

    /// <summary>Who reported it and when, plus when it was resolved.</summary>
    public string Details { get; }

    public IReadOnlyList<IssueAttachmentItemViewModel> Attachments { get; }
    public bool HasAttachments => Attachments.Count > 0;

    public IssueItemViewModel(SDK.Models.Issue issue, Func<IssueAttachmentItemViewModel, Task>? openAttachment = null)
    {
        Attachments = (issue.Attachments ?? [])
            .Select(a => new IssueAttachmentItemViewModel(a, openAttachment))
            .ToList();

        Id = issue.Id;
        Description = issue.Description?.Trim() ?? string.Empty;
        IsPinned = issue.IsPinned;
        IsResolved = issue.IsResolved;

        // Issues filed before titles existed fall back to the first line of their description
        Title = !string.IsNullOrWhiteSpace(issue.Title)
            ? issue.Title.Trim()
            : Description.Split('\n', 2)[0].Trim() is { Length: > 0 } firstLine ? firstLine : Localize(Strings.Game.Issues.Untitled);

        if (string.IsNullOrWhiteSpace(issue.Title) && Description.StartsWith(Title))
            Description = Description[Title.Length..].Trim();

        var details = string.IsNullOrWhiteSpace(issue.CreatedBy)
            ? Localize(Strings.Game.Issues.ReportedOn, FormatDate(issue.CreatedOn))
            : Localize(Strings.Game.Issues.ReportedByOn, issue.CreatedBy, FormatDate(issue.CreatedOn));

        if (issue.ResolvedOn is { } resolvedOn)
            details += $" · {Localize(Strings.Game.Issues.ResolvedOn, FormatDate(resolvedOn))}";

        Details = details;
    }

    private static string FormatDate(DateTime value)
        => (value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value)
            .ToLocalTime()
            .ToString("d MMM yyyy");
}

/// <summary>A file attached to an issue, opened from the Issues tab.</summary>
public partial class IssueAttachmentItemViewModel : ViewModelBase
{
    private readonly Func<IssueAttachmentItemViewModel, Task>? _open;

    public Guid Id { get; }
    public string FileName { get; }
    public string SizeText { get; }
    public bool IsImage { get; }
    public string IconName { get; }

    public IssueAttachmentItemViewModel(SDK.Models.IssueAttachment attachment, Func<IssueAttachmentItemViewModel, Task>? open)
    {
        _open = open;

        Id = attachment.Id;
        FileName = string.IsNullOrWhiteSpace(attachment.FileName) ? "attachment" : attachment.FileName;
        SizeText = ByteSizeLib.ByteSize.FromBytes(attachment.Size).ToString("0.#");
        IsImage = SDK.Helpers.IssueAttachmentRules.IsImage(FileName);
        IconName = Views.IssueAttachmentIcons.For(FileName);
    }

    // Runs one at a time, so the button is disabled while its file downloads
    [RelayCommand]
    private Task OpenAsync() => _open?.Invoke(this) ?? Task.CompletedTask;
}
