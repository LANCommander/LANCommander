using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using GameOverlay.Capture;
using LANCommander.Launcher.Data.Models;
using LANCommander.Launcher.Input;
using LANCommander.Launcher.ViewModels;
using LANCommander.Launcher.ViewModels.Overlay;
using LANCommander.Launcher.Views.Overlay;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Plugins.Events;
using LANCommander.SDK.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LauncherSettings = LANCommander.Launcher.Settings;
using AvaloniaGameOverlay = GameOverlay.Avalonia.GameOverlay;
using GameOverlayOptions = GameOverlay.Avalonia.GameOverlayOptions;
using OverlayHotkey = GameOverlay.Avalonia.OverlayHotkey;

namespace LANCommander.Launcher.Services;

/// <summary>
/// A user-facing notification routed into the in-game overlay (and, for mirrored OS toasts,
/// originating from <see cref="NotificationService"/>).
/// </summary>
public sealed record OverlayNotificationRequest(string Title, string? Message, string? IconPath);

/// <summary>
/// Injects the Avalonia game overlay into launched games, hosts the overlay UI, and drives the
/// screenshot / recording capture bound to each game. Registered as a singleton and eagerly resolved
/// at startup so its event-bus subscription is live before any game launches.
/// <para>
/// Windows-only for now (attach uses DLL injection + present-hooking, which is x64/Windows in this
/// integration). The service no-ops cleanly on other platforms, when Avalonia is not running
/// (headless), and when the feature is disabled in settings.
/// </para>
/// </summary>
public sealed class OverlayService : IDisposable
{
    private static readonly TimeSpan NowPlayingDuration = TimeSpan.FromSeconds(5);

    // How often to look for freshly spawned child processes of a launched game.
    private static readonly TimeSpan ChildScanInterval = TimeSpan.FromMilliseconds(750);

    private readonly IPluginEventBus _eventBus;
    private readonly SettingsProvider<LauncherSettings.Settings> _settingsProvider;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<OverlayService> _logger;
    private readonly NotificationService _notificationService;

    // One overlay per rendering process, keyed by PID: a game launched through a
    // loader can have several processes in its tree (the loader plus the real
    // renderer), and each gets its own injected payload and overlay UI.
    private readonly ConcurrentDictionary<int, OverlayInstance> _instances = new();
    // One child-process watcher per launched game, keyed by GameId.
    private readonly ConcurrentDictionary<Guid, GameWatch> _watches = new();
    private readonly IDisposable _launchPreparingSubscription;
    private readonly IDisposable _launchInjectingSubscription;
    private readonly IDisposable _launchedSubscription;
    private readonly IDisposable _exitedSubscription;

    // How long the injecting handler waits for the payload to inject before letting the SDK
    // resume the game anyway, so a slow or failing inject can never leave the game frozen.
    private static readonly TimeSpan InjectHandshakeTimeout = TimeSpan.FromSeconds(10);

    public OverlayService(
        IPluginEventBus eventBus,
        SettingsProvider<LauncherSettings.Settings> settingsProvider,
        IServiceProvider serviceProvider,
        ILogger<OverlayService> logger,
        NotificationService notificationService)
    {
        _eventBus = eventBus;
        _settingsProvider = settingsProvider;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _notificationService = notificationService;

        _launchPreparingSubscription = _eventBus.Subscribe<GameLaunchPreparingEvent>(OnGameLaunchPreparingAsync);
        _launchInjectingSubscription = _eventBus.Subscribe<GameLaunchInjectingEvent>(OnGameLaunchInjectingAsync);
        _launchedSubscription = _eventBus.Subscribe<GameLaunchedEvent>(OnGameLaunchedAsync);
        _exitedSubscription = _eventBus.Subscribe<GameAfterExitEvent>(OnGameAfterExitAsync);
        _notificationService.NotificationRaised += OnOsNotificationRaised;
    }

    private LauncherSettings.OverlaySettings Settings => _settingsProvider.CurrentValue.Overlay;

    // ── Game lifecycle ───────────────────────────────────────────────────────

    /// <summary>
    /// Linux: the overlay can't be injected into a running process, so the payload is preloaded
    /// instead. This adds it to the game's start environment (LD_PRELOAD for both bitnesses plus the
    /// overlay's Vulkan layer, which covers DXVK/VKD3D under Proton). The environment survives umu /
    /// Proton, so the payload lands in whichever process of the game's tree renders; the child watch
    /// started by <see cref="OnGameLaunchedAsync"/> then finds and attaches to it.
    /// </summary>
    private Task OnGameLaunchPreparingAsync(GameLaunchPreparingEvent evt, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || !IsEnabledForGame(evt.GameId))
            return Task.CompletedTask;

        try
        {
            if (!AvaloniaGameOverlay.ConfigureLaunchEnvironment(evt.Environment, msg => _logger.LogDebug("overlay: {Message}", msg)))
                _logger.LogWarning("Game overlay payload not found; game {GameId} will run without the overlay", evt.GameId);
        }
        catch (Exception ex)
        {
            // Never let overlay failures affect the game itself.
            _logger.LogWarning(ex, "Failed to prepare the overlay for game {GameId}", evt.GameId);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Injects the overlay into a game the SDK created suspended, before it runs a single instruction.
    /// The SDK blocks its resume on this handler returning, so we inject and then wait (bounded) for the
    /// payload to actually land — arming the D3D8/D3D9 CreateDevice hook before the game creates its
    /// device, the only way to overlay an exclusive-fullscreen title. The subsequent GameLaunchedEvent
    /// starts the child watch and logo; its re-attach is a no-op because this PID is already tracked.
    /// </summary>
    private async Task OnGameLaunchInjectingAsync(GameLaunchInjectingEvent evt, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || Application.Current is null || !IsEnabledForGame(evt.GameId))
            return;

        if (OverlaySuppressedForBitness(evt.ProcessId))
        {
            _logger.LogDebug("Overlay skipped for 32-bit game {GameId}: 32-bit overlay support is disabled", evt.GameId);
            return;
        }

        string gameTitle;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
            var game = await gameService.GetAsync(evt.GameId);
            gameTitle = game?.Title ?? "Game";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve title for game {GameId}; using a default", evt.GameId);
            gameTitle = "Game";
        }

        // Signalled by the overlay the instant its payload is injected (before the SDK resumes the game).
        var injected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                AttachOverlay(evt.GameId, evt.ProcessId, gameTitle, onInjected: () => injected.TrySetResult()));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inject game overlay into suspended process {Pid} for game {GameId}", evt.ProcessId, evt.GameId);
            return;
        }

        // Wait for the inject to land, but never longer than the timeout: the SDK is holding the game
        // suspended on this call, so we must return promptly even if injection is slow or silently fails.
        var completed = await Task.WhenAny(injected.Task, Task.Delay(InjectHandshakeTimeout, cancellationToken));
        if (completed != injected.Task)
            _logger.LogDebug("Overlay injection did not confirm within {Timeout}s for suspended process {Pid}; resuming anyway",
                InjectHandshakeTimeout.TotalSeconds, evt.ProcessId);
    }

    private async Task OnGameLaunchedAsync(GameLaunchedEvent evt, CancellationToken cancellationToken)
    {
        // The overlay attaches by DLL injection on Windows and to the payload preloaded by
        // OnGameLaunchPreparingAsync on Linux. It requires a running Avalonia UI thread, and is opt-in
        // (anti-cheat safety).
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) || Application.Current is null || !IsEnabledForGame(evt.GameId))
            return;

        if (OverlaySuppressedForBitness(evt.ProcessId))
        {
            _logger.LogDebug("Overlay skipped for 32-bit game {GameId}: 32-bit overlay support is disabled", evt.GameId);
            return;
        }

        string gameTitle;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
            var game = await gameService.GetAsync(evt.GameId);
            gameTitle = game?.Title ?? "Game";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve title for game {GameId}; using a default", evt.GameId);
            gameTitle = "Game";
        }

        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Windows: attach to the launched process directly, then watch its process tree so a
                // loader that spawns the real game (or any rendering child) also gets an overlay.
                // Linux: the launched process is often a wrapper (umu-run, a script) and the renderer a
                // Wine process several levels down, so attach only to processes the watch finds with a
                // live preloaded payload - the launched process itself included, for a native game.
                if (OperatingSystem.IsWindows())
                    AttachOverlay(evt.GameId, evt.ProcessId, gameTitle);
                StartChildWatch(evt.GameId, evt.ProcessId, gameTitle);
            });
        }
        catch (Exception ex)
        {
            // Never let overlay failures affect the game itself.
            _logger.LogWarning(ex, "Failed to attach game overlay to process {Pid} for game {GameId}", evt.ProcessId, evt.GameId);
        }

        // Resolve the logo off the UI thread; push it to the VM when ready.
        _ = ResolveLogoAsync(evt.GameId);
    }

    private void AttachOverlay(Guid gameId, int pid, string gameTitle, Action? onInjected = null)
    {
        // Never inject twice into the same process (the immediate root attach and the
        // child watcher can both reach the same PID).
        if (_instances.ContainsKey(pid))
        {
            // Already injected (e.g. via the suspended-launch handshake); nothing left to wait on.
            onInjected?.Invoke();
            return;
        }

        var options = new GameOverlayOptions
        {
            ToggleHotkey = MapHotkey(Settings),
            StartInteractive = false,
            TargetFps = Settings.OverlayFps,
            DiagnosticLog = msg => _logger.LogDebug("overlay: {Message}", msg),
            // Some engines (LÖVE/SDL2 titles like Balatro) can take longer than the 20s default to
            // reach their first present on a cold start (shader compile + asset load), which raced the
            // attach handshake and timed out. The payload detects presents reliably once the render loop
            // is running, so a longer window just tolerates slow startups.
            AttachTimeout = TimeSpan.FromSeconds(60),
            PayloadPath = ResolveWindowsPayloadPath(pid),
        };

        var overlay = AvaloniaGameOverlay.AttachToProcess(pid, options, afterInject: onInjected);

        var vm = new OverlayViewModel(this, gameId, gameTitle)
        {
            CaptureSupported = true,
            HotkeyKeys = DescribeHotkey(options.ToggleHotkey),
        };
        vm.ApplySettings(Settings);
        vm.ChatWindow.Chat = _chat;
        // The dock's close button and Escape hand input back to the game, as the hotkey does
        vm.CloseRequested += (_, _) => overlay.Interactive = false;

        // A child discovered after the game's logo already resolved still gets it: the watch caches
        // the bitmap so late attaches don't miss the artwork the root attach received via ResolveLogoAsync.
        if (_watches.TryGetValue(gameId, out var logoWatch) && logoWatch.Logo is { } cachedLogo)
            vm.SetLogo(cachedLogo);

        overlay.Content = new OverlayView { DataContext = vm };
        // Composite the overlay as a passive HUD so notifications and the logo can show without the
        // user opening (capturing input via) the overlay. The hotkey flips Interactive for controls.
        overlay.Visible = true;

        var instance = new OverlayInstance
        {
            GameId = gameId,
            Pid = pid,
            GameTitle = gameTitle,
            Overlay = overlay,
            ViewModel = vm,
        };

        overlay.Attached += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            vm.FlashNowPlaying(NowPlayingDuration);

            // Once the game is on screen, tell the player how to open the overlay
            var settings = Settings;
            if (settings.ShowHotkeyHint)
                vm.ScheduleHotkeyHint(TimeSpan.FromSeconds(Math.Clamp(settings.HotkeyHintDelaySeconds, 0, 120)));
        });
        overlay.GameExited += (_, _) =>
        {
            // GameExited also fires when attach fails before the overlay ever went live. With child
            // watching this is expected for non-rendering processes (e.g. a loader that never
            // presents), so it is only noise-level unless nothing in the game's tree ever attached.
            if (!overlay.IsAttached)
                _logger.LogDebug(overlay.LastError, "Overlay never attached to process {Pid} for game {GameId}", pid, gameId);

            TearDownInstance(pid);
        };

        // Reflect hotkey-driven interactivity into the VM so the control panel shows/hides. The
        // library exposes no change event, so poll at a low rate.
        var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        poll.Tick += (_, _) =>
        {
            vm.IsInteractive = overlay.Interactive;
            vm.IsRecording = instance.Recording is { IsActive: true };
        };
        poll.Start();
        instance.InteractivePoll = poll;

        _instances[pid] = instance;
    }

    private async Task OnGameAfterExitAsync(GameAfterExitEvent evt, CancellationToken cancellationToken)
    {
        await Dispatcher.UIThread.InvokeAsync(() => TearDownGame(evt.GameId));
    }

    // ── Child-process watching ──────────────────────────────────────────────────

    /// <summary>
    /// Watches a launched game's process tree and attaches an overlay to any descendant that
    /// starts rendering (has a main window). Covers loader/launcher executables that spawn the
    /// real game as a child, where the initially launched process never presents.
    /// </summary>
    private void StartChildWatch(Guid gameId, int rootPid, string gameTitle)
    {
        // A single launch drives one watch; guard against a second start (defensive against
        // both lifecycle events reaching here for the same game).
        if (_watches.ContainsKey(gameId))
            return;

        var watch = new GameWatch
        {
            GameId = gameId,
            RootPid = rootPid,
            GameTitle = gameTitle,
        };
        watch.Family.Add(rootPid);
        // On Windows the root is attached directly by the caller; don't let the scan retry it. On
        // Linux it is not, so the scan considers it like any other member of the tree.
        if (OperatingSystem.IsWindows())
            watch.Attempted.Add(rootPid);

        var timer = new DispatcherTimer { Interval = ChildScanInterval };
        timer.Tick += (_, _) => ScanChildren(watch);
        watch.Timer = timer;

        _watches[gameId] = watch;
        timer.Start();
    }

    private void StopChildWatch(Guid gameId)
    {
        if (_watches.TryRemove(gameId, out var watch))
            watch.Timer?.Stop();
    }

    /// <summary>Attaches overlays to newly discovered rendering descendants of a watched game.</summary>
    private void ScanChildren(GameWatch watch)
    {
        try
        {
            // Grow the known family from a fresh process snapshot: any process whose creator is
            // already in the family joins it. Accumulating across ticks keeps grandchildren
            // reachable even if an intermediate loader has already exited.
            var parents = ProcessTree.GetParentMap();

            bool grew;
            do
            {
                grew = false;
                foreach (var (pid, parentPid) in parents)
                {
                    if (watch.Family.Contains(parentPid) && watch.Family.Add(pid))
                        grew = true;
                }
            } while (grew);

            foreach (var pid in watch.Family)
            {
                if (!watch.Attempted.Contains(pid) && IsRenderingProcess(pid))
                {
                    watch.Attempted.Add(pid);
                    _logger.LogDebug("Attaching overlay to child process {Pid} of game {GameId}", pid, watch.GameId);
                    AttachOverlay(watch.GameId, pid, watch.GameTitle);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Child-process scan failed for game {GameId}", watch.GameId);
        }
    }

    /// <summary>
    /// Whether a process of the game's tree is worth attaching to. Windows: it has a main window.
    /// Linux: its preloaded payload has gone live, which happens once it presents frames, so
    /// wrappers, Wine helpers and loaders that never render are skipped without a futile attach.
    /// </summary>
    private static bool IsRenderingProcess(int pid)
        => OperatingSystem.IsWindows() ? HasMainWindow(pid) : AvaloniaGameOverlay.HasPreloadedPayload(pid);

    private static bool HasMainWindow(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainWindowHandle != IntPtr.Zero;
        }
        catch
        {
            // Process has already exited, or we can't query it.
            return false;
        }
    }

    // ── Teardown ─────────────────────────────────────────────────────────────────

    /// <summary>Tears down every overlay instance belonging to a game and stops its child watcher.</summary>
    private void TearDownGame(Guid gameId)
    {
        StopChildWatch(gameId);

        foreach (var pid in _instances.Where(kvp => kvp.Value.GameId == gameId).Select(kvp => kvp.Key).ToArray())
            TearDownInstance(pid);
    }

    /// <summary>Idempotent teardown of a single overlay instance, keyed by process id.</summary>
    private void TearDownInstance(int pid)
    {
        if (!_instances.TryRemove(pid, out var instance))
            return;

        instance.InteractivePoll?.Stop();
        // Stops its clock and lets go of the shared chat; its timers belong to the UI thread
        Dispatcher.UIThread.Post(instance.ViewModel.Dispose);

        // Finalise capture on a background thread, then dispose the overlay on the UI thread.
        _ = Task.Run(async () =>
        {
            try
            {
                if (instance.Recording is { } recording)
                    await recording.StopAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error stopping recording during overlay teardown for process {Pid}", pid);
            }

            try
            {
                if (instance.Capture is { } capture)
                    await capture.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing capture session during overlay teardown for process {Pid}", pid);
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                try
                {
                    instance.Overlay?.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error disposing overlay during teardown for process {Pid}", pid);
                }
            });
        });
    }

    // ── Logo ─────────────────────────────────────────────────────────────────

    private async Task ResolveLogoAsync(Guid gameId)
    {
        try
        {
            string? path = null;

            using (var scope = _serviceProvider.CreateScope())
            {
                var mediaService = scope.ServiceProvider.GetRequiredService<MediaService>();

                // Prefer the Logo; fall back to Cover so there is always something to show.
                var media = await mediaService.Query(m => m.GameId == gameId
                        && (m.Type == MediaType.Logo || m.Type == MediaType.Cover))
                    .OrderBy(m => m.Type == MediaType.Logo ? 0 : 1)
                    .FirstOrDefaultAsync();

                if (media != null)
                {
                    if (!mediaService.FileExists(media))
                        await mediaService.DownloadAsync(media);

                    var candidate = mediaService.GetImagePath(media);
                    if (File.Exists(candidate))
                        path = candidate;
                }
            }

            if (path is null)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                try
                {
                    // One bitmap can back several overlay UIs (loader + child renderer). Cache it on
                    // the watch so children discovered after this runs still pick it up on attach.
                    var bitmap = new Bitmap(path);
                    if (_watches.TryGetValue(gameId, out var watch))
                        watch.Logo = bitmap;
                    foreach (var instance in _instances.Values.Where(i => i.GameId == gameId))
                        instance.ViewModel.SetLogo(bitmap);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not load overlay logo image for game {GameId}", gameId);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve overlay logo for game {GameId}", gameId);
        }
    }

    // ── Notifications ──────────────────────────────────────────────────────────

    private void OnOsNotificationRaised(OverlayNotificationRequest request)
    {
        var settings = Settings;
        if (!settings.Enabled || !settings.MirrorOsNotifications || !settings.ShowOverlayNotifications)
            return;

        _ = ShowNotificationToAllAsync(request);
    }

    /// <summary>Shows a notification card in every live overlay.</summary>
    public async Task ShowNotificationToAllAsync(OverlayNotificationRequest request)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var instance in _instances.Values)
                Push(instance, request);
        });
    }

    /// <summary>Shows a notification card in every live overlay for a specific game.</summary>
    public async Task ShowNotificationAsync(Guid gameId, OverlayNotificationRequest request)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var instance in _instances.Values.Where(i => i.GameId == gameId))
                Push(instance, request);
        });
    }

    /// <summary>
    /// Picks the overlay instance to route a game's capture/recording through: prefer one whose
    /// payload has actually attached (i.e. is rendering), falling back to any instance for the game.
    /// </summary>
    private bool TryResolveInstance(Guid gameId, out OverlayInstance instance)
    {
        var candidates = _instances.Values.Where(i => i.GameId == gameId).ToArray();
        instance = candidates.FirstOrDefault(i => i.Overlay.IsAttached) ?? candidates.FirstOrDefault()!;
        return instance is not null;
    }

    private void Push(OverlayInstance instance, OverlayNotificationRequest request)
    {
        if (!Settings.ShowOverlayNotifications)
            return;

        instance.ViewModel.PushNotification(new OverlayNotificationViewModel
        {
            Title = request.Title,
            Message = request.Message,
            IconPath = request.IconPath,
        });
    }

    // ── Capture: screenshots & recording ───────────────────────────────────────

    public async Task<string?> CaptureScreenshotAsync(Guid gameId)
    {
        if (!TryResolveInstance(gameId, out var instance))
            return null;

        try
        {
            var session = await EnsureCaptureAsync(instance);
            if (session is null)
                return null;

            var directory = ResolveDirectory(Settings.ScreenshotOutputDirectory, Environment.SpecialFolder.MyPictures);
            var path = Path.Combine(directory, $"{SanitizeFileName(instance.GameTitle)} {Timestamp()}.png");

            await session.SaveScreenshotAsync(path, ScreenshotFormat.Auto);

            await ShowNotificationAsync(gameId, new OverlayNotificationRequest("Screenshot saved", Path.GetFileName(path), null));
            return path;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to capture screenshot for game {GameId}", gameId);
            await ShowNotificationAsync(gameId, new OverlayNotificationRequest("Screenshot failed", ex.Message, null));
            return null;
        }
    }

    public async Task StartRecordingAsync(Guid gameId)
    {
        if (!TryResolveInstance(gameId, out var instance))
            return;

        if (instance.Recording is { IsActive: true })
            return;

        try
        {
            var session = await EnsureCaptureAsync(instance);
            if (session is null)
                return;

            var directory = ResolveDirectory(Settings.RecordingOutputDirectory, Environment.SpecialFolder.MyVideos);
            var path = Path.Combine(directory, $"{SanitizeFileName(instance.GameTitle)} {Timestamp()}.mp4");

            instance.Recording = await session.StartRecordingAsync(BuildRecordingOptions(path, Settings));

            await Dispatcher.UIThread.InvokeAsync(() => { instance.ViewModel.IsRecording = true; });
            await ShowNotificationAsync(gameId, new OverlayNotificationRequest("Recording started", null, null));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start recording for game {GameId}", gameId);
            await ShowNotificationAsync(gameId, new OverlayNotificationRequest("Recording failed", ex.Message, null));
        }
    }

    public async Task StopRecordingAsync(Guid gameId)
    {
        if (!TryResolveInstance(gameId, out var instance) || instance.Recording is null)
            return;

        try
        {
            var output = instance.Recording.OutputPath;
            await instance.Recording.StopAsync();
            await instance.Recording.DisposeAsync();
            instance.Recording = null;

            await Dispatcher.UIThread.InvokeAsync(() => { instance.ViewModel.IsRecording = false; });
            await ShowNotificationAsync(gameId, new OverlayNotificationRequest("Recording saved", Path.GetFileName(output), null));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to stop recording for game {GameId}", gameId);
        }
    }

    private async Task<CaptureSession?> EnsureCaptureAsync(OverlayInstance instance)
    {
        if (instance.Capture is not null)
            return instance.Capture;

        try
        {
            instance.Capture = await CaptureSession.CreateAsync(CaptureTarget.FromProcess(instance.Pid));
            return instance.Capture;
        }
        catch (PlatformNotSupportedException ex)
        {
            _logger.LogWarning(ex, "Capture is not supported on this platform for game {GameId}", instance.GameId);
            await Dispatcher.UIThread.InvokeAsync(() => { instance.ViewModel.CaptureSupported = false; });
            await ShowNotificationAsync(instance.GameId, new OverlayNotificationRequest("Capture unavailable", "No capture backend on this platform", null));
            return null;
        }
    }

    // ── Per-game enablement ─────────────────────────────────────────────────────

    /// <summary>True when the overlay feature is on globally (the per-game toggle only matters then).</summary>
    public bool OverlayFeatureEnabled => Settings.Enabled;

    /// <summary>Whether the overlay is allowed to inject into a specific game.</summary>
    public bool IsEnabledForGame(Guid gameId) => Settings.Enabled && !Settings.DisabledGameIds.Contains(gameId);

    /// <summary>Enables or disables the overlay for a single game (the per-game opt-out list).</summary>
    public void SetEnabledForGame(Guid gameId, bool enabled)
    {
        _settingsProvider.Update(s =>
        {
            s.Overlay.DisabledGameIds.Remove(gameId);
            if (!enabled)
                s.Overlay.DisabledGameIds.Add(gameId);
        });
    }

    // ── Bitness gating ───────────────────────────────────────────────────────────

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    /// <summary>
    /// True when the target is a 32-bit (WoW64) game and 32-bit overlay support is disabled. 32-bit
    /// titles are overwhelmingly the old / dgVoodoo-wrapped games whose graphics the overlay's
    /// compositing currently destabilises, so they are skipped by default; 64-bit games are always
    /// allowed. Detection works on a suspended process (it reads the image type, not WoW64 state).
    /// </summary>
    private bool OverlaySuppressedForBitness(int pid)
        => !Settings.EnableForThirtyTwoBitGames && IsProcess32Bit(pid);

    /// <summary>
    /// The payload matching the game's bitness under <c>Data\Libraries\GameOverlay\{x64,x86}\</c>, where
    /// release builds ship it (CI builds it on Windows; the launcher itself is published from Linux,
    /// where the overlay project can't build it). Null falls back to the overlay library's own
    /// discovery (beside the executable, or a CMake build tree), which covers local builds.
    /// </summary>
    private static string? ResolveWindowsPayloadPath(int pid)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var architecture = IsProcess32Bit(pid) ? "x86" : "x64";
        var path = Path.Combine(LauncherLibraries.GameOverlayDirectory, architecture, "GameOverlay.Native.dll");

        return File.Exists(path) ? path : null;
    }

    private static bool IsProcess32Bit(int pid)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
            return false; // Can't determine bitness — don't suppress on uncertainty.

        try
        {
            return IsWow64Process(handle, out var isWow64) && isWow64;
        }
        finally
        {
            CloseProcessHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process(IntPtr process, [MarshalAs(UnmanagedType.Bool)] out bool wow64);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "CloseHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseProcessHandle(IntPtr handle);

    // ── Settings changed from inside the overlay ────────────────────────────────

    /// <summary>The overlay settings as they are now.</summary>
    public LauncherSettings.OverlaySettings CurrentSettings => Settings;

    /// <summary>
    /// Saves a change made in an overlay's settings window and applies it to every running overlay,
    /// so two overlays (a loader and its renderer) never disagree.
    /// </summary>
    public void UpdateSettings(Action<LauncherSettings.OverlaySettings> change)
    {
        _settingsProvider.Update(s => change(s.Overlay));
        ApplySettingsToOverlays();
    }

    /// <summary>Re-applies the saved settings to every running overlay, e.g. after the launcher's Settings page saves.</summary>
    public void ApplySettingsToOverlays()
    {
        var settings = Settings;

        Dispatcher.UIThread.Post(() =>
        {
            foreach (var instance in _instances.Values)
                instance.ViewModel.ApplySettings(settings);
        });
    }

    /// <summary>Whether chat messages raise a notification (desktop and, mirrored, the overlay).</summary>
    public bool ChatNotificationsEnabled => _settingsProvider.CurrentValue.Notifications.NotifyOnChatMessage;

    public void SetChatNotificationsEnabled(bool value)
        => _settingsProvider.Update(s => s.Notifications.NotifyOnChatMessage = value);

    // ── Chat ─────────────────────────────────────────────────────────────────

    private ChatWindowViewModel? _chat;

    /// <summary>
    /// Hands the overlay the launcher's chat once the user is signed in, so the overlay shows the same
    /// conversations as the chat window. Null (offline, signed out) leaves the overlay's chat unavailable.
    /// </summary>
    public void AttachChat(ChatWindowViewModel? chat)
    {
        _chat = chat;

        Dispatcher.UIThread.Post(() =>
        {
            foreach (var instance in _instances.Values)
                instance.ViewModel.ChatWindow.Chat = chat;
        });
    }

    // ── Mapping helpers ─────────────────────────────────────────────────────────

    private OverlayHotkey? MapHotkey(LauncherSettings.OverlaySettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ToggleHotkeyKey))
            return null;

        if (Hotkeys.ParseKey(settings.ToggleHotkeyKey) is not { } key)
        {
            _logger.LogWarning("Invalid overlay hotkey key '{Key}', using Shift+F1", settings.ToggleHotkeyKey);
            return new OverlayHotkey(Key.F1, KeyModifiers.Shift);
        }

        return new OverlayHotkey(key, Hotkeys.ParseModifiers(settings.ToggleHotkeyModifiers));
    }

    /// <summary>The hotkey as keycap labels, e.g. ["Ctrl", "Shift", "F1"], modifiers first.</summary>
    private static IReadOnlyList<string> DescribeHotkey(OverlayHotkey? hotkey) =>
        hotkey is { } h ? Hotkeys.Describe(h.Key, h.Modifiers) : [];

    private static RecordingOptions BuildRecordingOptions(string outputPath, LauncherSettings.OverlaySettings settings)
    {
        return new RecordingOptions
        {
            OutputPath = outputPath,
            Video = new VideoOptions
            {
                Codec = settings.Codec == LauncherSettings.OverlayVideoCodec.Hevc ? VideoCodec.Hevc : VideoCodec.H264,
                UseHardware = settings.UseHardwareEncoder,
                FrameRate = settings.CaptureFps,
                Quality = settings.Quality switch
                {
                    LauncherSettings.OverlayVideoQuality.Low => VideoQuality.Low,
                    LauncherSettings.OverlayVideoQuality.Medium => VideoQuality.Medium,
                    LauncherSettings.OverlayVideoQuality.VeryHigh => VideoQuality.VeryHigh,
                    _ => VideoQuality.High,
                },
            },
            Audio = new AudioOptions
            {
                SystemLoopback = settings.CaptureSystemAudio,
                Microphone = settings.CaptureMicrophone ? MicrophoneOptions.Default : null,
            },
        };
    }

    private static string ResolveDirectory(string configured, Environment.SpecialFolder fallback)
    {
        var directory = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(fallback), "LANCommander")
            : configured;

        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c));
    }

    private static string Timestamp() => DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss");

    public void Dispose()
    {
        _launchPreparingSubscription.Dispose();
        _launchInjectingSubscription.Dispose();
        _launchedSubscription.Dispose();
        _exitedSubscription.Dispose();
        _notificationService.NotificationRaised -= OnOsNotificationRaised;

        foreach (var gameId in _watches.Keys.ToArray())
            StopChildWatch(gameId);

        foreach (var pid in _instances.Keys.ToArray())
            TearDownInstance(pid);
    }

    private sealed class OverlayInstance
    {
        public required Guid GameId { get; init; }
        public required int Pid { get; init; }
        public required string GameTitle { get; init; }
        public required AvaloniaGameOverlay Overlay { get; init; }
        public required OverlayViewModel ViewModel { get; init; }
        public CaptureSession? Capture { get; set; }
        public RecordingSession? Recording { get; set; }
        public DispatcherTimer? InteractivePoll { get; set; }
    }

    /// <summary>Tracks the process tree of one launched game so child renderers can be discovered.</summary>
    private sealed class GameWatch
    {
        public required Guid GameId { get; init; }
        public required int RootPid { get; init; }
        public required string GameTitle { get; init; }
        public DispatcherTimer? Timer { get; set; }

        // Resolved once and reused so children discovered later still get the logo.
        public Bitmap? Logo { get; set; }

        // Every PID known to belong to this game's process tree (accumulates across scans).
        public HashSet<int> Family { get; } = new();
        // PIDs we have already tried to attach to, so each is only injected once.
        public HashSet<int> Attempted { get; } = new();
    }

    /// <summary>
    /// Reads process → parent-process relationships: from a single Toolhelp snapshot on Windows, from
    /// /proc on Linux.
    /// </summary>
    private static class ProcessTree
    {
        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private static readonly IntPtr InvalidHandle = new(-1);

        public static IReadOnlyList<(int Pid, int ParentPid)> GetParentMap()
        {
            if (OperatingSystem.IsLinux())
                return GetParentMapLinux();

            var result = new List<(int, int)>();

            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == InvalidHandle)
                return result;

            try
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32FirstW(snapshot, ref entry))
                    return result;

                do
                {
                    result.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID));
                } while (Process32NextW(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }

            return result;
        }

        private static IReadOnlyList<(int Pid, int ParentPid)> GetParentMapLinux()
        {
            var result = new List<(int, int)>();

            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out int pid))
                    continue;

                try
                {
                    // "pid (comm) state ppid ...": comm may itself contain spaces or parentheses, so
                    // the fields are read after its last ')'.
                    string stat = File.ReadAllText(Path.Combine(dir, "stat"));
                    int close = stat.LastIndexOf(')');
                    if (close < 0)
                        continue;

                    string[] fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length > 1 && int.TryParse(fields[1], out int parentPid))
                        result.Add((pid, parentPid));
                }
                catch (IOException)
                {
                    // Exited between listing and reading
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            return result;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
