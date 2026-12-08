using System.IO.Compression;
using Bunit;
using LANCommander.SDK.Enums;
using LANCommander.Server.Services;
using LANCommander.Server.Services.PeerToPeer;
using LANCommander.Server.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using DataArchive = LANCommander.Server.Data.Models.Archive;
using DataGame = LANCommander.Server.Data.Models.Game;
using DataStorageLocation = LANCommander.Server.Data.Models.StorageLocation;

namespace LANCommander.Server.UI.Tests.Components;

/// <summary>
/// The archive editor shows whether each archive is prepared for peer-to-peer transfers, and offers
/// to prepare it, only while peer-to-peer transfers are enabled.
/// </summary>
[Collection("BUnit")]
public class ArchiveEditorPeerToPeerTests : BUnitTestContext
{
    public ArchiveEditorPeerToPeerTests(BUnitServerFixture fixture) : base(fixture)
    {
    }

    readonly List<(Guid GameId, Guid ArchiveId, Guid StorageLocationId)> _seeded = [];

    /// <summary>The bUnit database is shared with every other test in the collection, so seeded rows go again.</summary>
    async Task CleanUpAsync()
    {
        using (var scope = Fixture.Factory.RealServices.CreateScope())
        {
            var archiveService = scope.ServiceProvider.GetRequiredService<ArchiveService>();
            var gameService = scope.ServiceProvider.GetRequiredService<GameService>();
            var storageLocationService = scope.ServiceProvider.GetRequiredService<StorageLocationService>();

            foreach (var (gameId, archiveId, storageLocationId) in _seeded)
            {
                if (await archiveService.GetAsync(archiveId) is { } archive)
                    await archiveService.DeleteAsync(archive);

                if (await gameService.GetAsync(gameId) is { } game)
                    await gameService.DeleteAsync(game);

                if (await storageLocationService.GetAsync(storageLocationId) is { } storageLocation)
                    await storageLocationService.DeleteAsync(storageLocation);
            }
        }
    }

    async Task<(Guid GameId, Guid ArchiveId)> SeedGameWithArchiveAsync()
    {
        using var scope = Fixture.Factory.RealServices.CreateScope();

        var storageLocation = await scope.ServiceProvider.GetRequiredService<StorageLocationService>().AddAsync(new DataStorageLocation
        {
            Path = Path.Combine(Path.GetTempPath(), "LANCommander.UI.Tests", Guid.NewGuid().ToString("N")),
            Type = StorageLocationType.Archive,
        });

        var game = await scope.ServiceProvider.GetRequiredService<GameService>().AddAsync(new DataGame
        {
            Title = $"Peer-to-Peer {Guid.NewGuid():N}",
        });

        var archiveService = scope.ServiceProvider.GetRequiredService<ArchiveService>();
        var archive = await archiveService.AddAsync(new DataArchive
        {
            ObjectKey = Guid.NewGuid().ToString(),
            StorageLocationId = storageLocation.Id,
            GameId = game.Id,
            Version = "1.0",
        });

        var path = await archiveService.GetArchiveFileLocationAsync(archive);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var stream = zip.CreateEntry("game.exe").Open();
            stream.Write(new byte[4096]);
        }

        _seeded.Add((game.Id, archive.Id, storageLocation.Id));

        return (game.Id, archive.Id);
    }

    void SetPeerToPeerEnabled(bool enabled) =>
        Fixture.Factory.RealServices.GetRequiredService<SettingsProvider<Settings.Settings>>()
            .CurrentValue.Server.Archives.PeerToPeer.Enabled = enabled;

    IRenderedComponent<ArchiveEditor> RenderEditor(Guid gameId) =>
        Render<ArchiveEditor>(parameters => parameters.AddCascadingValue("GameId", gameId));

    [Fact]
    public async Task ShowsEachArchivesPeerToPeerStatusWhenEnabled()
    {
        var (gameId, archiveId) = await SeedGameWithArchiveAsync();

        SetPeerToPeerEnabled(true);

        try
        {
            var editor = RenderEditor(gameId);

            editor.WaitForAssertion(() => Assert.Contains("Not prepared", editor.Markup), TimeSpan.FromSeconds(10));
            Assert.Single(editor.FindAll("[aria-label='Prepare for peer-to-peer transfers']"));

            using (var scope = Fixture.Factory.RealServices.CreateScope())
                await scope.ServiceProvider.GetRequiredService<ArchivePeerToPeerService>().PrepareAsync(archiveId);

            // Reloading the table re-reads every status
            editor.Find("button:contains('Recalculate File Sizes')").Click();

            editor.WaitForAssertion(() => Assert.Contains("Ready", editor.Markup), TimeSpan.FromSeconds(10));
        }
        finally
        {
            SetPeerToPeerEnabled(false);
            await CleanUpAsync();
        }
    }

    [Fact]
    public async Task HidesPeerToPeerWhenDisabled()
    {
        var (gameId, _) = await SeedGameWithArchiveAsync();

        SetPeerToPeerEnabled(false);

        try
        {
            var editor = RenderEditor(gameId);

            editor.WaitForAssertion(() => Assert.Contains("1.0", editor.Markup), TimeSpan.FromSeconds(10));
            Assert.DoesNotContain("Peer-to-Peer", editor.Markup);
            Assert.Empty(editor.FindAll("[aria-label='Prepare for peer-to-peer transfers']"));
        }
        finally
        {
            await CleanUpAsync();
        }
    }
}
