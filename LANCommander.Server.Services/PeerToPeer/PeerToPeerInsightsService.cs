using System.Net;
using LANCommander.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace LANCommander.Server.Services.PeerToPeer;

/// <summary>A launcher in a swarm, or the server seed.</summary>
/// <param name="Address">Where other launchers reach it; null for the server and launchers on its machine.</param>
/// <param name="Progress">How much of the archive it has, 0 to 1, when the archive's size is known.</param>
/// <param name="Downloaded">What it reported downloading since it joined; nothing for the server.</param>
/// <param name="Uploaded">What it reported sending to other launchers, or what the server sent.</param>
/// <param name="UploadRate">Bytes a second, right now; only known for the server.</param>
public sealed record PeerToPeerInsightsPeer(
    bool IsServer,
    string UserName,
    IPAddress? Address,
    int Port,
    bool IsSeeder,
    double? Progress,
    long Downloaded,
    long Uploaded,
    long? UploadRate,
    int? Connections,
    DateTimeOffset? FirstSeen,
    DateTimeOffset? LastSeen);

/// <summary>Everyone transferring one archive.</summary>
/// <param name="Title">What the archive belongs to: a game, redistributable or tool.</param>
public sealed record PeerToPeerInsightsSwarm(
    Guid ArchiveId,
    string InfoHash,
    string Title,
    string? Version,
    Guid? GameId,
    long Size,
    IReadOnlyList<PeerToPeerInsightsPeer> Peers)
{
    public int Downloaders => Peers.Count(p => !p.IsServer && !p.IsSeeder);
    public int Sharers => Peers.Count(p => !p.IsServer && p.IsSeeder);
}

/// <summary>What peer-to-peer transfers are doing now, and have done since the server started.</summary>
/// <param name="FromLaunchers">What launchers sent each other.</param>
/// <param name="FromServer">What the server seed sent launchers.</param>
public sealed record PeerToPeerInsights(
    bool Enabled,
    DateTimeOffset Since,
    PeerToPeerSeedStatus Seed,
    IReadOnlyList<PeerToPeerInsightsSwarm> Swarms,
    long Downloaded,
    long FromLaunchers,
    long FromServer,
    long EntryRequests,
    long EntryBytes)
{
    /// <summary>Launchers in any swarm, counted once each.</summary>
    public int Launchers => Swarms.SelectMany(s => s.Peers).Where(p => !p.IsServer).Select(p => p.UserName + "@" + p.Address + ":" + p.Port).Distinct().Count();

    /// <summary>The share of peer-to-peer traffic that didn't come from the server, 0 to 1.</summary>
    public double? LauncherShare => FromLaunchers + FromServer > 0 ? (double)FromLaunchers / (FromLaunchers + FromServer) : null;

    /// <summary>How many bytes the seed decompressed per compressed byte it served.</summary>
    public double? DecompressionAmplification => Seed.DeflatedBytesRead > 0 ? (double)Seed.BytesDecompressed / Seed.DeflatedBytesRead : null;
}

/// <summary>Puts the tracker, the server seed and the running totals together for the admin dashboard.</summary>
public sealed class PeerToPeerInsightsService(
    SettingsProvider<Settings.Settings> settingsProvider,
    PeerToPeerTracker tracker,
    PeerToPeerSeedService seedService,
    PeerToPeerStatistics statistics,
    IDbContextFactory<DatabaseContext> contextFactory)
{
    /// <summary>The server's own name in swarms, as on its peer tickets.</summary>
    public const string ServerName = PeerTicketAuthority.ServerUserName;

    public async Task<PeerToPeerInsights> GetAsync(CancellationToken cancellationToken = default)
    {
        var swarms = tracker.GetSwarms();
        var seed = seedService.GetStatus();

        var archiveIds = swarms.Select(s => s.ArchiveId).Concat(seed.Archives.Select(a => a.ArchiveId)).Distinct().ToList();

        Dictionary<Guid, ArchiveDetails> archives;

        await using (var context = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            archives = await context.Set<Data.Models.Archive>()
                .AsNoTracking()
                .Where(a => archiveIds.Contains(a.Id))
                .Select(a => new ArchiveDetails(
                    a.Id,
                    a.Game != null ? a.Game.Title : a.Redistributable != null ? a.Redistributable.Name : a.Tool != null ? a.Tool.Name : null,
                    a.Version,
                    a.GameId,
                    a.UncompressedSize))
                .ToDictionaryAsync(a => a.Id, cancellationToken);
        }

        var result = new List<PeerToPeerInsightsSwarm>();

        foreach (var archiveId in archiveIds)
        {
            var swarm = swarms.FirstOrDefault(s => s.ArchiveId == archiveId);
            var seeding = seed.Archives.FirstOrDefault(a => a.ArchiveId == archiveId);
            var details = archives.GetValueOrDefault(archiveId);
            var size = details?.Size ?? 0;

            var peers = (swarm?.Peers ?? []).Select(p => new PeerToPeerInsightsPeer(
                false,
                p.UserName,
                p.Address,
                p.Port,
                p.IsSeeder,
                p.IsSeeder ? 1 : size > 0 ? Math.Clamp(1 - (double)p.Left / size, 0, 1) : null,
                p.Downloaded,
                p.Uploaded,
                null,
                null,
                p.FirstSeen,
                p.LastSeen)).ToList();

            if (seeding != null)
                peers.Insert(0, new PeerToPeerInsightsPeer(true, ServerName, null, seed.Port ?? 0, true, 1, 0, seeding.BytesSent, seeding.UploadRate, seeding.Connections, null, null));

            result.Add(new PeerToPeerInsightsSwarm(
                archiveId,
                swarm?.InfoHash ?? seeding!.InfoHash,
                details?.Title ?? "Deleted archive",
                details?.Version,
                details?.GameId,
                size,
                peers));
        }

        return new PeerToPeerInsights(
            settingsProvider.CurrentValue.Server.Archives.PeerToPeer.Enabled,
            statistics.Since,
            seed,
            result.OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Version).ToList(),
            statistics.LauncherBytesDownloaded,
            statistics.LauncherBytesUploaded,
            seed.BytesSent,
            statistics.EntryRequests,
            statistics.EntryBytes);
    }

    sealed record ArchiveDetails(Guid Id, string? Title, string? Version, Guid? GameId, long Size);
}
