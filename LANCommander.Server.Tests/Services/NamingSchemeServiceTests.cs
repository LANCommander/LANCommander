using LANCommander.SDK.Enums;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Services;
using LANCommander.Server.Services.Storage;
using Shouldly;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace LANCommander.Server.Tests.Services;

/// <summary>Naming schemes as the real archive and media services apply them.</summary>
[Collection("Application")]
public class NamingSchemeServiceTests(ApplicationFixture fixture) : BaseTest(fixture)
{
    Settings.Settings Settings => GetService<SettingsProvider<Settings.Settings>>().CurrentValue;

    [Fact]
    public async Task NewMediaIsSavedWhereTheSchemeSays()
    {
        await EnsureStorageLocationsExistAsync();

        var mediaService = GetService<MediaService>();
        var game = await GetService<GameService>().AddAsync(new Game { Title = "Scheme: Media" });

        Settings.Server.Media.NamingScheme = "Media/{Game.Title}/{Media.Type}-{Media.Id}.{Media.Extension}";

        try
        {
            using var image = new Image<Rgba32>(64, 96, new Rgba32(40, 90, 160));
            using var stream = new MemoryStream();
            await image.SaveAsPngAsync(stream);
            stream.Position = 0;

            var media = await mediaService.WriteToFileAsync(new Media
            {
                GameId = game.Id,
                Type = MediaType.Cover,
                MimeType = "image/png",
                Crc32 = "",
            }, stream);

            var stored = await mediaService.Include(m => m.StorageLocation).GetAsync(media.Id);

            stored.ObjectKey.ShouldBe($"Media/Scheme_ Media/Cover-{media.Id}.png");
            File.Exists(MediaService.GetMediaPath(stored)).ShouldBeTrue();
            File.Exists(MediaService.GetMediaPath(stored.FileId, stored.StorageLocation)).ShouldBeFalse();
        }
        finally
        {
            Settings.Server.Media.NamingScheme = "";
        }
    }

    [Fact]
    public async Task SavingAnArchiveLoadedBeforeARenameKeepsTheNewName()
    {
        var storagePath = await EnsureStorageLocationsExistAsync();

        var archiveService = GetService<ArchiveService>();
        var storageLocation = await GetService<StorageLocationService>().FirstOrDefaultAsync(l => l.Path == storagePath && l.Type == StorageLocationType.Archive);
        var game = await GetService<GameService>().AddAsync(new Game { Title = "Scheme Stale" });

        var archive = await archiveService.AddAsync(new Archive
        {
            GameId = game.Id,
            Version = "1.0",
            ObjectKey = Guid.NewGuid().ToString(),
            StorageLocationId = storageLocation.Id,
        });

        await File.WriteAllTextAsync(Path.Combine(storagePath, archive.ObjectKey), "zip");

        var stale = await archiveService.GetAsync(archive.Id);

        Settings.Server.Archives.NamingSchemes.Game = "{Game.Title}/{Archive.Id}.zip";

        try
        {
            await archiveService.ApplyNamingSchemeAsync(archive.Id);
        }
        finally
        {
            Settings.Server.Archives.NamingSchemes.Game = "";
        }

        stale.Version = "1.0.1";
        await archiveService.UpdateAsync(stale);

        var stored = await archiveService.GetAsync(archive.Id);

        stored.Version.ShouldBe("1.0.1");
        stored.ObjectKey.ShouldBe($"Scheme Stale/{archive.Id}.zip");
        File.Exists(await archiveService.GetArchiveFileLocationAsync(stored)).ShouldBeTrue();
    }
}
