using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using LANCommander.SDK.SaveSync;
using LANCommander.SDK.Services;
using LANCommander.SDK.Utilities;
using ManifestGame = LANCommander.SDK.Models.Manifest.Game;
using ManifestSavePath = LANCommander.SDK.Models.Manifest.SavePath;

namespace LANCommander.SDK.Tests.Utilities;

public class SaveSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lc-savesync-{Guid.NewGuid()}");
    private readonly ManifestGame _manifest;
    private readonly SaveClient _saveClient = new(null!, null!, null!, new RecordingLogger<SaveClient>());
    private readonly Server _server;
    private readonly Resolver _resolver = new();
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();

    private string Install => Path.Combine(_root, "game");
    private string SaveFile => Path.Combine(Install, "saves", "slot1.sav");

    public SaveSyncTests()
    {
        _manifest = new ManifestGame
        {
            Id = Guid.NewGuid(),
            Title = "Sync",
            SavePaths = [new ManifestSavePath { Id = Guid.NewGuid(), Type = SavePathType.File, Path = "saves", WorkingDirectory = "{InstallDir}" }],
        };

        var manifestPath = ManifestHelper.GetPath(Install, _manifest.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        File.WriteAllText(manifestPath, ManifestHelper.Serialize(_manifest));

        _server = new Server(_saveClient, _manifest, _root);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private SaveSyncService Sync => new(_server, _saveClient, null!, [_resolver], Path.Combine(_root, "state"));

    private void Play(string progress)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SaveFile)!);
        File.WriteAllText(SaveFile, progress);
    }

    private async Task Session(string progress)
    {
        await Sync.PrepareAsync(Install, _manifest.Id, null);
        Play(progress);
        await Sync.UploadAsync(Install, _manifest.Id);
    }

    [Fact]
    public async Task NewProfileStartsCleanAndDoesNotReceiveTheOtherSave()
    {
        _server.User = Alice;
        await Session("alice");

        _server.User = Bob;
        await Sync.PrepareAsync(Install, _manifest.Id, null);
        await Sync.UploadAsync(Install, _manifest.Id);

        Assert.False(File.Exists(SaveFile));
        Assert.Null(await _server.GetLatestAsync(_manifest.Id));

        _server.User = Alice;
        await Sync.PrepareAsync(Install, _manifest.Id, null);
        Assert.Equal("alice", File.ReadAllText(SaveFile));
    }

    [Fact]
    public async Task PreviousPlayerIsUsedWhenNoStateExists()
    {
        Play("alice");
        _server.User = Bob;

        await Sync.PrepareAsync(Install, _manifest.Id, null, previousPlayerId: Alice);

        Assert.False(File.Exists(SaveFile));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "state", "Backups"), "*.zip", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OfflineProgressSurvivesANoProgressSessionElsewhere()
    {
        _server.User = Alice;
        await Session("level 1");
        Play("level 5");                       // played without the launcher
        await _server.AddAsync("level 1");     // older client elsewhere re-uploads with no progress

        await Sync.PrepareAsync(Install, _manifest.Id, null);

        Assert.Equal("level 5", File.ReadAllText(SaveFile));
        Assert.Equal(0, _resolver.Asked);
    }

    [Theory]
    [InlineData(SaveConflictChoice.KeepLocal, "level 5")]
    [InlineData(SaveConflictChoice.KeepServer, "level 3")]
    public async Task AsksWhenBothSidesChanged(SaveConflictChoice choice, string expected)
    {
        _server.User = Alice;
        await Session("level 1");
        Play("level 5");
        await _server.AddAsync("level 3");
        _resolver.Choice = choice;

        await Sync.PrepareAsync(Install, _manifest.Id, null);

        Assert.Equal(1, _resolver.Asked);
        Assert.Equal(expected, File.ReadAllText(SaveFile));

        await Sync.UploadAsync(Install, _manifest.Id);
        Assert.Equal(choice == SaveConflictChoice.KeepLocal ? 3 : 2, _server.Uploads);
    }

    [Fact]
    public async Task CancelLeavesBothSidesAlone()
    {
        _server.User = Alice;
        await Session("level 1");
        Play("level 5");
        await _server.AddAsync("level 3");
        _resolver.Choice = SaveConflictChoice.Cancel;

        await Assert.ThrowsAsync<OperationCanceledException>(() => Sync.PrepareAsync(Install, _manifest.Id, null));
        Assert.Equal("level 5", File.ReadAllText(SaveFile));
        Assert.Equal(2, _server.Uploads);
    }

    [Fact]
    public async Task DownloadsWhenOnlyTheServerChanged()
    {
        _server.User = Alice;
        await Session("level 1");
        await _server.AddAsync("level 3");

        await Sync.PrepareAsync(Install, _manifest.Id, null);

        Assert.Equal("level 3", File.ReadAllText(SaveFile));
        Assert.Equal(0, _resolver.Asked);
    }

    [Fact]
    public async Task RestoresWhenLocalSaveWasRemoved()
    {
        _server.User = Alice;
        await Session("level 1");
        File.Delete(SaveFile);

        await Sync.PrepareAsync(Install, _manifest.Id, null);

        Assert.Equal("level 1", File.ReadAllText(SaveFile));
    }

    [Fact]
    public async Task NewProfileGetsShippedDefaultsBack()
    {
        Play("default");
        _server.User = Alice;
        await Sync.OnInstalledAsync(Install, _manifest.Id);
        await Session("alice");

        _server.User = Bob;
        await Sync.PrepareAsync(Install, _manifest.Id, null);

        Assert.Equal("default", File.ReadAllText(SaveFile));
    }

    [Fact]
    public async Task ReinstallDoesNotOverwriteLeftoverProgress()
    {
        _server.User = Alice;
        await Session("level 1");
        Play("level 5");

        await Sync.OnInstalledAsync(Install, _manifest.Id);

        Assert.Equal("level 5", File.ReadAllText(SaveFile));
    }

    private async Task<CloudSaveState> State(bool includeServer = false) =>
        (await Sync.GetStatusAsync(Install, _manifest.Id, includeServer: includeServer)).State;

    [Fact]
    public async Task StatusFollowsChangesOnEitherSide()
    {
        _server.User = Alice;
        Assert.Equal(CloudSaveState.NoSaves, await State());

        await Session("level 1");
        Assert.Equal(CloudSaveState.UpToDate, await State());
        Assert.Equal(CloudSaveState.UpToDate, await State(true));

        Play("level 5");
        Assert.Equal(CloudSaveState.NotUploaded, await State(true));

        await _server.AddAsync("level 3");
        Assert.Equal(CloudSaveState.Conflict, await State());

        await Sync.UseServerAsync(Install, _manifest.Id);
        Assert.Equal("level 3", File.ReadAllText(SaveFile));
        Assert.Equal(CloudSaveState.UpToDate, await State());

        await _server.AddAsync("level 7");
        Assert.Equal(CloudSaveState.NewerInCloud, await State());
    }

    [Fact]
    public async Task KeepLocalUploadsButNotForAnotherProfile()
    {
        _server.User = Alice;
        await Session("level 1");
        Play("level 5");

        await Sync.KeepLocalAsync(Install, _manifest.Id);
        Assert.Equal(CloudSaveState.UpToDate, await State(true));

        _server.User = Bob;
        Assert.Equal(CloudSaveState.OtherProfile, await State());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sync.KeepLocalAsync(Install, _manifest.Id));
    }

    private class Resolver : ISaveConflictResolver
    {
        public bool IsEnabled => true;
        public int Asked;
        public SaveConflictChoice Choice;

        public Task<SaveConflictChoice> ResolveAsync(SaveConflict conflict)
        {
            Asked++;
            return Task.FromResult(Choice);
        }
    }

    private class Server(SaveClient client, ManifestGame manifest, string root) : ISaveRemote
    {
        private readonly Dictionary<Guid, (GameSave Save, byte[] Data)> _latest = new();
        public Guid User;
        public int Uploads;

        public Task<Guid> GetUserIdAsync() => Task.FromResult(User);

        public Task<GameSave> GetLatestAsync(Guid gameId) =>
            Task.FromResult(_latest.TryGetValue(User, out var v) ? v.Save : null!);

        public async Task<FileInfo> DownloadLatestAsync(Guid gameId)
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString());
            await File.WriteAllBytesAsync(path, _latest[User].Data);
            return new FileInfo(path);
        }

        public async Task<GameSave> UploadAsync(string installDirectory, Guid gameId)
        {
            using var packed = await client.PackAsync(installDirectory, manifest);
            var save = new GameSave { Id = Guid.NewGuid(), CreatedOn = DateTime.UtcNow };
            _latest[User] = (save, ((MemoryStream)packed).ToArray());
            Uploads++;
            return save;
        }

        /// <summary>A save uploaded from another computer.</summary>
        public async Task AddAsync(string progress)
        {
            var other = Path.Combine(root, Guid.NewGuid().ToString());
            Directory.CreateDirectory(Path.Combine(other, "saves"));
            await File.WriteAllTextAsync(Path.Combine(other, "saves", "slot1.sav"), progress);
            await UploadAsync(other, manifest.Id);
        }
    }
}
