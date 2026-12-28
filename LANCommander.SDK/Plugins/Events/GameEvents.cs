using System;
using System.Collections.Generic;

namespace LANCommander.SDK.Plugins.Events;

/// <summary>Raised just before a game install begins.</summary>
public sealed record GameInstallingEvent(Guid GameId, string? InstallDirectory);

/// <summary>Raised after a game has finished installing.</summary>
public sealed record GameInstalledEvent(Guid GameId, string InstallDirectory);

/// <summary>Raised when a game install fails.</summary>
public sealed record GameInstallFailedEvent(Guid GameId, string? InstallDirectory);

/// <summary>Raised just before a game is uninstalled.</summary>
public sealed record GameUninstallingEvent(Guid GameId, string? InstallDirectory);

/// <summary>Raised after a game has finished uninstalling.</summary>
public sealed record GameUninstalledEvent(Guid GameId);

/// <summary>Raised immediately before a game's executable is launched.</summary>
public sealed record GameBeforeLaunchEvent(Guid GameId, string InstallDirectory, string? Action);

/// <summary>
/// Raised just before a game's process is started, once its command line and compatibility
/// environment (e.g. umu/Proton) are final. Handlers may add or change variables in
/// <paramref name="Environment"/>, a copy of the environment the game will start with; the
/// launch waits for all handlers (subject to a timeout) and then applies their changes. This is
/// how an overlay that is preloaded rather than injected (Linux: <c>LD_PRELOAD</c> and a Vulkan
/// layer) gets into a game, including one started through a wrapper such as umu, whose
/// environment reaches the rendering process several processes down.
/// </summary>
public sealed record GameLaunchPreparingEvent(Guid GameId, string InstallDirectory, IDictionary<string, string?> Environment);

/// <summary>
/// Raised while a freshly created game process is still suspended, before it runs a
/// single instruction. Handlers that must act before the game initializes its graphics
/// device — chiefly the overlay, whose D3D8/D3D9 hooks have to be armed before an
/// exclusive-fullscreen title creates its device — do their work here. The launch blocks
/// until all handlers return (subject to a timeout), then resumes the process. Only fired
/// for launches that go through the suspended path (plain, non-elevated executables).
/// </summary>
public sealed record GameLaunchInjectingEvent(Guid GameId, int ProcessId, string InstallDirectory);

/// <summary>Raised immediately after a game's process has started, carrying its process id.</summary>
public sealed record GameLaunchedEvent(Guid GameId, int ProcessId, string InstallDirectory);

/// <summary>Raised immediately after a launched game process exits.</summary>
public sealed record GameAfterExitEvent(Guid GameId, string InstallDirectory);

/// <summary>Raised whenever the install/download queue changes.</summary>
public sealed record InstallQueueChangedEvent;
