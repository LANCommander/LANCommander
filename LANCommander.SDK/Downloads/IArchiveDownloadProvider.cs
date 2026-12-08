#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;

namespace LANCommander.SDK.Downloads;

/// <summary>
/// A way of getting an archive's files into an install. <see cref="Clients.GameClient"/> asks each
/// provider in turn; the first that takes the download delivers the files into an
/// <see cref="ArchiveInstallTarget"/>, which keeps the install's records. The server's HTTP download
/// comes last and always takes it.
/// </summary>
/// <remarks>
/// Internal until a provider outside the SDK proves the shape. Before it's offered to plugins: the
/// target should check each file's CRC against the server's listing (only the built-in providers,
/// which verify what they receive, deliver files today), providers should be registered through
/// DI, and seeding-style work after an install needs install lifecycle events of its own.
/// </remarks>
internal interface IArchiveDownloadProvider
{
    /// <summary>Shown in logs.</summary>
    string Name { get; }

    /// <summary>
    /// Whether this provider can deliver the archive. Returns null when it can't (turned off, the
    /// archive isn't offered this way), so the next provider is asked.
    /// </summary>
    Task<IArchiveDownload?> PrepareAsync(ArchiveDownloadRequest request, CancellationToken cancellationToken);
}

/// <summary>A download a provider has agreed to make.</summary>
internal interface IArchiveDownload
{
    /// <summary>
    /// Delivers the archive's files into <paramref name="target"/>, leaving out those it says are
    /// already there. A provider that returns <see cref="ArchiveDownloadOutcome.Unavailable"/> or
    /// throws hands over to the next one, which picks up what's still missing.
    /// </summary>
    Task<ArchiveDownloadOutcome> DownloadAsync(ArchiveInstallTarget target, CancellationToken cancellationToken);
}

internal enum ArchiveDownloadOutcome
{
    /// <summary>Every file the install needs is in place.</summary>
    Completed,

    /// <summary>This provider couldn't deliver after all; the next one is asked.</summary>
    Unavailable,

    /// <summary>The player cancelled.</summary>
    Canceled,
}

/// <summary>What's being installed and where.</summary>
/// <param name="ArchiveId">The archive, when known. Null only for a game whose latest download isn't tied to a version.</param>
/// <param name="Latest">Whether this is the server's latest download of the game rather than a specific archive.</param>
/// <param name="SkipFiles">Files already verified on disk from an earlier attempt; providers leave them alone.</param>
internal sealed record ArchiveDownloadRequest(
    Game Game,
    Guid? ArchiveId,
    bool Latest,
    string Destination,
    IReadOnlyCollection<string>? SkipFiles = null);

/// <summary>How an install is going. Null values are left as they were.</summary>
internal sealed record ArchiveTransferProgress(
    InstallStatus Status,
    long? BytesTransferred = null,
    long? TotalBytes = null,
    long? Speed = null,
    TimeSpan? TimeRemaining = null);
