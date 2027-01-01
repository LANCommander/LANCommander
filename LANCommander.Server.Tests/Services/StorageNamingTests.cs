using LANCommander.SDK.Enums;
using LANCommander.Server.Data;
using LANCommander.Server.Data.Models;
using LANCommander.Server.Services.PeerToPeer;
using LANCommander.Server.Services.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using ZiggyCreatures.Caching.Fusion;

namespace LANCommander.Server.Tests.Services;

/// <summary>
/// Naming schemes for new uploads, and the tool that renames existing files. Runs against its own database
/// and storage folder, so renaming everything can't touch files other tests rely on.
/// </summary>
[Collection("Application")]
public class StorageNamingTests : BaseTest, IDisposable
{
    readonly string _root;
    readonly Settings.Settings _settings = new();
    readonly IDbContextFactory<DatabaseContext> _contextFactory;
    readonly StorageNamingService _naming;
    readonly StorageRenameService _rename;

    public StorageNamingTests(ApplicationFixture fixture) : base(fixture)
    {
        _root = Path.Combine(Path.GetTempPath(), "lc-naming-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        var services = new ServiceCollection();
        var databaseName = $"naming-{Guid.NewGuid():N}";
        services.AddDbContextFactory<DatabaseContext>(o => o.UseInMemoryDatabase(databaseName));
        _contextFactory = services.BuildServiceProvider().GetRequiredService<IDbContextFactory<DatabaseContext>>();

        var settingsProvider = new SettingsProvider<Settings.Settings>(
            new StubOptionsMonitor<Settings.Settings>(_settings),
            Path.Combine(_root, "Settings.yml"));

        _naming = new StorageNamingService(
            NullLogger<StorageNamingService>.Instance,
            settingsProvider,
            _contextFactory,
            GetService<IFusionCache>(),
            GetService<PeerToPeerSeedService>());

        _rename = new StorageRenameService(NullLogger<StorageRenameService>.Instance, _contextFactory, _naming);
    }

    void IDisposable.Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        Dispose();
    }

    #region Helpers

    async Task<StorageLocation> StorageLocationAsync(StorageLocationType type = StorageLocationType.Archive)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var location = await context.Set<StorageLocation>().FirstOrDefaultAsync(l => l.Type == type);

        if (location != null)
            return location;

        location = new StorageLocation { Id = Guid.NewGuid(), Path = _root, Type = type, Default = true };

        context.Add(location);
        await context.SaveChangesAsync();

        return location;
    }

    async Task<Game> GameAsync(string title)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        var game = new Game { Id = Guid.NewGuid(), Title = title };

        context.Add(game);
        await context.SaveChangesAsync();

        return game;
    }

    /// <summary>An archive stored the original way, under a GUID, with a file on disk unless told otherwise.</summary>
    async Task<Archive> ArchiveAsync(Game game, string version, string? gameVersion = null, bool withFile = true, string? key = null)
    {
        var location = await StorageLocationAsync();

        await using var context = await _contextFactory.CreateDbContextAsync();

        var archive = new Archive
        {
            Id = Guid.NewGuid(),
            GameId = game.Id,
            Version = version,
            ObjectKey = key ?? Guid.NewGuid().ToString(),
            StorageLocationId = location.Id,
        };

        context.Add(archive);

        if (gameVersion != null)
        {
            context.Add(new GameVersion { Id = Guid.NewGuid(), GameId = game.Id, Version = gameVersion, Archive = archive });
        }

        await context.SaveChangesAsync();

        if (withFile)
            WriteFile(archive.ObjectKey, $"archive {archive.Id}");

        return archive;
    }

    async Task<Media> MediaAsync(Game game, MediaType type, bool withThumbnail = true)
    {
        var location = await StorageLocationAsync(StorageLocationType.Media);

        await using var context = await _contextFactory.CreateDbContextAsync();

        var media = new Media
        {
            Id = Guid.NewGuid(),
            FileId = Guid.NewGuid(),
            GameId = game.Id,
            Type = type,
            MimeType = "image/png",
            Crc32 = "",
            StorageLocationId = location.Id,
        };

        context.Add(media);
        await context.SaveChangesAsync();

        WriteFile(media.FileId.ToString(), $"media {media.Id}");

        if (withThumbnail)
            WriteFile($"{media.FileId}.Thumb", $"thumbnail {media.Id}");

        return media;
    }

    void WriteFile(string key, string contents)
    {
        var path = ObjectKeyTemplate.ResolvePath(_root, key);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    string ReadFile(string key) => File.ReadAllText(ObjectKeyTemplate.ResolvePath(_root, key));

    bool FileExists(string key) => File.Exists(ObjectKeyTemplate.ResolvePath(_root, key));

    async Task<string> KeyOfArchiveAsync(Guid id)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        return (await context.Set<Archive>().FirstAsync(a => a.Id == id)).ObjectKey;
    }

    async Task<string?> KeyOfMediaAsync(Guid id)
    {
        await using var context = await _contextFactory.CreateDbContextAsync();

        return (await context.Set<Media>().FirstAsync(m => m.Id == id)).ObjectKey;
    }

    sealed class StubOptionsMonitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    #endregion

    [Fact]
    public async Task ANewArchiveIsMovedToWhereItsSchemeSays()
    {
        _settings.Server.Archives.NamingSchemes.Game = "Uploads/{Game.Title}/{Game.Version}/{Archive.Version}.zip";

        var game = await GameAsync("Doom: The Return");
        var archive = await ArchiveAsync(game, "1.9.1", gameVersion: "1.9");
        var guidPath = ObjectKeyTemplate.ResolvePath(_root, archive.ObjectKey);

        await _naming.ApplyToArchiveAsync(archive.Id);

        var key = await KeyOfArchiveAsync(archive.Id);

        key.ShouldBe("Uploads/Doom_ The Return/1.9/1.9.1.zip");
        ReadFile(key).ShouldBe($"archive {archive.Id}");
        File.Exists(guidPath).ShouldBeFalse();
    }

    [Fact]
    public async Task WithoutASchemeANewArchiveKeepsItsGuid()
    {
        var game = await GameAsync("No Scheme");
        var archive = await ArchiveAsync(game, "1.0");

        await _naming.ApplyToArchiveAsync(archive.Id);

        (await KeyOfArchiveAsync(archive.Id)).ShouldBe(archive.ObjectKey);
    }

    [Fact]
    public async Task ANewArchiveWhoseNameIsTakenGetsANumberedName()
    {
        _settings.Server.Archives.NamingSchemes.Game = "{Game.Title}/{Archive.Version}.zip";

        var game = await GameAsync("Quake");
        var first = await ArchiveAsync(game, "1.0");
        var second = await ArchiveAsync(game, "1.0");

        // A stray file no archive knows about is left alone too
        WriteFile("Quake/1.0 (2).zip", "stray");

        await _naming.ApplyToArchiveAsync(first.Id);
        await _naming.ApplyToArchiveAsync(second.Id);

        (await KeyOfArchiveAsync(first.Id)).ShouldBe("Quake/1.0.zip");
        (await KeyOfArchiveAsync(second.Id)).ShouldBe("Quake/1.0 (3).zip");
        ReadFile("Quake/1.0 (2).zip").ShouldBe("stray");
    }

    [Fact]
    public async Task ScanningChangesNothing()
    {
        _settings.Server.Archives.NamingSchemes.Game = "Games/{Game.Title}/{Archive.Id}.zip";

        var game = await GameAsync("Heretic");
        var archive = await ArchiveAsync(game, "1.3");

        var plan = await _rename.PlanAsync(archives: true, media: true);

        plan.Items.ShouldHaveSingleItem().NewKey.ShouldBe($"Games/Heretic/{archive.Id}.zip");
        plan.Ready.ShouldBe(1);
        (await KeyOfArchiveAsync(archive.Id)).ShouldBe(archive.ObjectKey);
        FileExists(archive.ObjectKey).ShouldBeTrue();
    }

    [Fact]
    public async Task RenamesExistingArchivesAndRemovesFoldersLeftEmpty()
    {
        _settings.Server.Archives.NamingSchemes.Game = "Old/{Game.Title}/{Archive.Version}.zip";

        var game = await GameAsync("Hexen");
        var archive = await ArchiveAsync(game, "1.1");

        await _naming.ApplyToArchiveAsync(archive.Id);
        (await KeyOfArchiveAsync(archive.Id)).ShouldBe("Old/Hexen/1.1.zip");

        _settings.Server.Archives.NamingSchemes.Game = "New/{Game.Title} {Archive.Version}.zip";

        var result = await _rename.ExecuteAsync(archives: true, media: false);

        result.Renamed.ShouldBe(1);
        result.Failures.ShouldBeEmpty();
        (await KeyOfArchiveAsync(archive.Id)).ShouldBe("New/Hexen 1.1.zip");
        ReadFile("New/Hexen 1.1.zip").ShouldBe($"archive {archive.Id}");
        Directory.Exists(Path.Combine(_root, "Old")).ShouldBeFalse();
    }

    [Fact]
    public async Task ReportsArchivesThatWouldBeGivenTheSameName()
    {
        _settings.Server.Archives.NamingSchemes.Game = "{Game.Title}/{Archive.Version}.zip";

        var game = await GameAsync("Duplicates");
        var first = await ArchiveAsync(game, "2.0");
        var second = await ArchiveAsync(game, "2.0");
        var other = await ArchiveAsync(game, "2.1");

        var plan = await _rename.PlanAsync(archives: true, media: false);

        plan.Items.Single(i => i.Id == first.Id).Status.ShouldBe(StorageRenameStatus.Collision);
        plan.Items.Single(i => i.Id == second.Id).Status.ShouldBe(StorageRenameStatus.Collision);
        plan.Items.Single(i => i.Id == other.Id).Status.ShouldBe(StorageRenameStatus.Ready);

        var result = await _rename.ExecuteAsync(archives: true, media: false);

        result.Renamed.ShouldBe(1);
        (await KeyOfArchiveAsync(first.Id)).ShouldBe(first.ObjectKey);
        (await KeyOfArchiveAsync(second.Id)).ShouldBe(second.ObjectKey);
        (await KeyOfArchiveAsync(other.Id)).ShouldBe("Duplicates/2.1.zip");
    }

    [Fact]
    public async Task ReportsNamesTakenByFilesThatStayPut()
    {
        _settings.Server.Archives.NamingSchemes.Game = "{Game.Title}.zip";

        var game = await GameAsync("Taken");
        var archive = await ArchiveAsync(game, "1.0");

        // Not in the database at all
        WriteFile("Taken.zip", "someone else's file");

        var plan = await _rename.PlanAsync(archives: true, media: false);

        var item = plan.Items.ShouldHaveSingleItem();
        item.Status.ShouldBe(StorageRenameStatus.Collision);
        item.Reason.ShouldNotBeNull();

        (await _rename.ExecuteAsync(archives: true, media: false)).Renamed.ShouldBe(0);
        ReadFile("Taken.zip").ShouldBe("someone else's file");
        FileExists(archive.ObjectKey).ShouldBeTrue();
    }

    [Fact]
    public async Task ReportsNamesUsedByRecordsThatArentBeingRenamed()
    {
        var game = await GameAsync("Blocked");

        // Already named in a way media renaming won't touch
        var archive = await ArchiveAsync(game, "1.0", key: "Blocked/Cover.png");

        _settings.Server.Media.NamingScheme = "{Game.Title}/{Media.Type}.{Media.Extension}";

        // Archives and media share a folder in these tests
        var media = await MediaAsync(game, MediaType.Cover);

        var plan = await _rename.PlanAsync(archives: false, media: true);

        var item = plan.Items.ShouldHaveSingleItem();
        item.Id.ShouldBe(media.Id);
        item.Status.ShouldBe(StorageRenameStatus.Collision);
        ReadFile(archive.ObjectKey).ShouldBe($"archive {archive.Id}");
    }

    [Fact]
    public async Task ReportsArchivesWhoseFileIsMissing()
    {
        _settings.Server.Archives.NamingSchemes.Game = "{Game.Title}/{Archive.Id}.zip";

        var game = await GameAsync("Missing");
        var archive = await ArchiveAsync(game, "1.0", withFile: false);

        var plan = await _rename.PlanAsync(archives: true, media: false);

        plan.Items.ShouldHaveSingleItem().Status.ShouldBe(StorageRenameStatus.MissingFile);
        (await _rename.ExecuteAsync(archives: true, media: false)).Renamed.ShouldBe(0);
        (await KeyOfArchiveAsync(archive.Id)).ShouldBe(archive.ObjectKey);
    }

    [Fact]
    public async Task SwapsNamesBetweenArchives()
    {
        var game = await GameAsync("Swap");
        var first = await ArchiveAsync(game, "A", key: "Swap/B.zip");
        var second = await ArchiveAsync(game, "B", key: "Swap/A.zip");

        _settings.Server.Archives.NamingSchemes.Game = "{Game.Title}/{Archive.Version}.zip";

        var plan = await _rename.PlanAsync(archives: true, media: false);
        plan.Ready.ShouldBe(2);

        var result = await _rename.ExecuteAsync(archives: true, media: false);

        result.Failures.ShouldBeEmpty();
        result.Renamed.ShouldBe(2);
        (await KeyOfArchiveAsync(first.Id)).ShouldBe("Swap/A.zip");
        (await KeyOfArchiveAsync(second.Id)).ShouldBe("Swap/B.zip");
        ReadFile("Swap/A.zip").ShouldBe($"archive {first.Id}");
        ReadFile("Swap/B.zip").ShouldBe($"archive {second.Id}");
    }

    [Fact]
    public async Task MovesIntoANameAnotherArchiveIsLeaving()
    {
        var game = await GameAsync("Chain");
        var first = await ArchiveAsync(game, "1", key: "Chain/2.zip");
        var second = await ArchiveAsync(game, "2", key: "Chain/3.zip");

        _settings.Server.Archives.NamingSchemes.Game = "{Game.Title}/{Archive.Version}.zip";

        var result = await _rename.ExecuteAsync(archives: true, media: false);

        result.Failures.ShouldBeEmpty();
        (await KeyOfArchiveAsync(first.Id)).ShouldBe("Chain/1.zip");
        (await KeyOfArchiveAsync(second.Id)).ShouldBe("Chain/2.zip");
        ReadFile("Chain/2.zip").ShouldBe($"archive {second.Id}");
    }

    [Fact]
    public async Task RenamesMediaAlongWithItsThumbnail()
    {
        _settings.Server.Media.NamingScheme = "Media/{Game.Title}/{Media.Type}-{Media.FileId}.{Media.Extension}";

        var game = await GameAsync("Painted");
        var media = await MediaAsync(game, MediaType.Cover);
        WriteFile($"{media.FileId}.w256.Thumb", "sized thumbnail");

        var result = await _rename.ExecuteAsync(archives: false, media: true);

        var key = $"Media/Painted/Cover-{media.FileId}.png";

        result.Renamed.ShouldBe(1);
        (await KeyOfMediaAsync(media.Id)).ShouldBe(key);
        ReadFile(key).ShouldBe($"media {media.Id}");
        ReadFile($"{key}.Thumb").ShouldBe($"thumbnail {media.Id}");
        FileExists(media.FileId.ToString()).ShouldBeFalse();
        FileExists($"{media.FileId}.Thumb").ShouldBeFalse();
        FileExists($"{media.FileId}.w256.Thumb").ShouldBeFalse();
    }

    [Fact]
    public async Task ReportsANameThatWouldHaveToBeAFolderToo()
    {
        var game = await GameAsync("Nest");
        var parent = await ArchiveAsync(game, "x");
        var child = await ArchiveAsync(game, "x/y");

        // "/" in a version is replaced, so force the clash with the game title as a file and a folder
        _settings.Server.Archives.NamingSchemes.Game = "{Game.Title}";
        var single = await _rename.PlanAsync(archives: true, media: false);
        single.Items.ShouldAllBe(i => i.Status == StorageRenameStatus.Collision);

        WriteFile("Nest", "a file where a folder would go");
        _settings.Server.Archives.NamingSchemes.Game = "{Game.Title}/{Archive.Id}.zip";

        var plan = await _rename.PlanAsync(archives: true, media: false);

        plan.Items.Single(i => i.Id == parent.Id).Status.ShouldBe(StorageRenameStatus.Collision);
        plan.Items.Single(i => i.Id == child.Id).Status.ShouldBe(StorageRenameStatus.Collision);
    }
}
