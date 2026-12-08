using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.SDK.PeerToPeer;
using LANCommander.Server.Endpoints;
using LANCommander.Server.Services;
using LANCommander.Server.Services.PeerToPeer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using DataArchive = LANCommander.Server.Data.Models.Archive;
using DataGame = LANCommander.Server.Data.Models.Game;
using DataStorageLocation = LANCommander.Server.Data.Models.StorageLocation;

namespace LANCommander.Server.Tests.Services;

/// <summary>Seeds prepared archives and turns peer-to-peer on for the in-memory server and the SDK client.</summary>
public abstract class PeerToPeerTestBase(ApplicationFixture fixture) : BaseTest(fixture)
{
    protected static PeerToPeerClient PeerToPeerClient => ApplicationFixture.Instance.ClientServiceProvider.GetRequiredService<PeerToPeerClient>();

    protected async Task<(DataGame Game, DataArchive Archive, Dictionary<string, (byte[] Data, CompressionLevel Level)> Contents)> SeedPreparedArchiveAsync()
    {
        var storageLocation = await GetService<StorageLocationService>().AddAsync(new DataStorageLocation
        {
            Path = GetTemporaryDirectory(),
            Type = StorageLocationType.Archive,
        });

        var game = await GetService<GameService>().AddAsync(new DataGame { Title = $"Peer-to-Peer {Guid.NewGuid():N}" });

        var archiveService = GetService<ArchiveService>();
        var archive = await archiveService.AddAsync(new DataArchive
        {
            ObjectKey = Guid.NewGuid().ToString(),
            StorageLocationId = storageLocation.Id,
            GameId = game.Id,
            Version = "1.0",
        });

        var contents = ArchivePeerToPeerUnitTests.SampleContents();
        ArchivePeerToPeerUnitTests.WriteArchive(await archiveService.GetArchiveFileLocationAsync(archive), contents);

        await GetService<ArchivePeerToPeerService>().PrepareAsync(archive.Id);

        return (game, archive, contents);
    }

    protected static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    protected async Task WithPeerToPeerAsync(int port, Func<Task> test)
    {
        var settings = GetService<SettingsProvider<Settings.Settings>>().CurrentValue.Server.Archives.PeerToPeer;
        var seed = GetService<PeerToPeerSeedService>();
        var previous = (settings.Enabled, settings.Port);

        settings.Enabled = true;
        settings.Port = port;

        PeerToPeerClient.ConnectTimeout = TimeSpan.FromSeconds(3);
        PeerToPeerClient.StallTimeout = TimeSpan.FromSeconds(5);

        await EnsureAdminUserCreatedAsync();
        await AuthenticateAsync(TestConstants.AdminUserName, TestConstants.AdminInitialPassword);

        try
        {
            await test();
        }
        finally
        {
            await PeerToPeerClient.StopAllSeedingAsync();

            (settings.Enabled, settings.Port) = previous;
            await seed.ReconcileAsync();
        }
    }

    protected static void ShouldHaveExtracted(string destination, Dictionary<string, (byte[] Data, CompressionLevel Level)> contents, bool checkTimes = true)
    {
        foreach (var (name, (data, _)) in contents)
        {
            var path = Path.Combine(destination, name);

            if (name.EndsWith('/'))
            {
                Directory.Exists(path).ShouldBeTrue(name);
                continue;
            }

            File.ReadAllBytes(path).ShouldBe(data, name);
            if (checkTimes)
                File.GetLastWriteTime(path).ShouldBe(ArchivePeerToPeerUnitTests.EntryTime, name);
        }
    }

    protected static SDK.Models.Game ClientGame(DataGame game) => new() { Id = game.Id, Title = game.Title };

    /// <summary>The version an archive belongs to, as the launcher passes it, so the install records it.</summary>
    protected static SDK.Models.AppliedArchiveInfo Applied(DataArchive archive) => new() { ArchiveId = archive.Id, Version = "1.0" };
}
