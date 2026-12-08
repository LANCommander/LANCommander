using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Downloads;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.SDK.Tests.Install;

/// <summary>
/// How <see cref="GameClient"/> works through its download providers: one that can't deliver hands
/// over to the next, which fetches only what's still missing, and the install records every file
/// whichever provider delivered it.
/// </summary>
public sealed class ArchiveDownloadProviderTests : IDisposable
{
    readonly string _destination = Path.Combine(Path.GetTempPath(), "LANCommander.SDK.Tests", Guid.NewGuid().ToString("N"));
    readonly Game _game = new() { Id = Guid.NewGuid(), Title = "Provider Test" };

    static readonly string[] ArchiveFiles = ["Data/a.bin", "Data/b.bin", "game.exe"];

    public void Dispose()
    {
        if (Directory.Exists(_destination))
            Directory.Delete(_destination, true);
    }

    static GameClient CreateClient(params IArchiveDownloadProvider[] providers) =>
        new(NullLogger<GameClient>.Instance, null!, null!, null!, new TestSettingsProvider(),
            null!, null!, null!, null!, null!, null!, null!, [])
        {
            DownloadProviders = providers,
        };

    readonly Guid _archiveId = Guid.NewGuid();

    Task<ExtractionResult> InstallAsync(GameClient client, bool cleanUpOnFailure = false, IReadOnlyCollection<string>? skipFiles = null, CancellationToken cancellationToken = default) =>
        client.InstallArchiveAsync(
            new ArchiveDownloadRequest(_game, _archiveId, Latest: false, _destination, skipFiles),
            new AppliedArchiveInfo { ArchiveId = _archiveId, Version = "1.0" },
            cleanUpOnFailure,
            "It broke",
            cancellationToken);

    string[] FileList() =>
        File.ReadAllLines(GameClient.GetMetadataFilePath(_destination, _game.Id, InstallHistoryHelper.FileListFilename))
            .Select(line => line.Split(" | ")[0])
            .ToArray();

    [Fact]
    public async Task AProviderThatStopsPartwayHandsTheRestToTheNext()
    {
        var first = new FakeProvider("first", deliver: ["Data/a.bin"], then: new IOException("peers went away"));
        var second = new FakeProvider("second", deliver: ArchiveFiles);

        var result = await InstallAsync(CreateClient(first, second));

        Assert.True(result.Success);
        Assert.Equal(["Data/a.bin"], first.Delivered);
        Assert.Equal(["Data/b.bin", "game.exe"], second.Delivered);
        Assert.Equal(ArchiveFiles, result.Files.Select(f => f.EntryPath).Order());
        Assert.Equal(ArchiveFiles, FileList().Order());
        Assert.All(ArchiveFiles, path => Assert.True(File.Exists(Path.Combine(_destination, path))));
    }

    [Fact]
    public async Task ProvidersThatDeclineOrHaveNothingAreSkipped()
    {
        var notOffered = new FakeProvider("not offered", deliver: ArchiveFiles, offer: false);
        var unavailable = new FakeProvider("unavailable", deliver: [], outcome: ArchiveDownloadOutcome.Unavailable);
        var last = new FakeProvider("last", deliver: ArchiveFiles);

        var result = await InstallAsync(CreateClient(notOffered, unavailable, last));

        Assert.True(result.Success);
        Assert.False(notOffered.Downloaded);
        Assert.True(unavailable.Downloaded);
        Assert.Equal(ArchiveFiles, last.Delivered);
    }

    [Fact]
    public async Task FilesVerifiedBeforehandAreRecordedButNotDeliveredAgain()
    {
        var provider = new FakeProvider("only", deliver: ArchiveFiles);

        var result = await InstallAsync(CreateClient(provider), skipFiles: ["game.exe"]);

        Assert.True(result.Success);
        Assert.Equal(["Data/a.bin", "Data/b.bin"], provider.Delivered);
        Assert.Contains("game.exe", FileList());
    }

    [Fact]
    public async Task WhenTheLastProviderFailsWhatThisInstallCreatedIsRemoved()
    {
        Directory.CreateDirectory(Path.Combine(_destination, "Data"));
        File.WriteAllText(Path.Combine(_destination, "Data", "b.bin"), "already here");

        var first = new FakeProvider("first", deliver: ["Data/a.bin", "Data/b.bin"], then: new IOException("peers went away"));
        var last = new FakeProvider("last", deliver: ["game.exe"], then: new InvalidDataException("corrupt"));

        var ex = await Assert.ThrowsAsync<Exception>(() => InstallAsync(CreateClient(first, last), cleanUpOnFailure: true));

        Assert.Equal("It broke", ex.Message);
        Assert.False(File.Exists(Path.Combine(_destination, "Data", "a.bin")));
        Assert.False(File.Exists(Path.Combine(_destination, "game.exe")));

        // It was there before the install, so it isn't the install's to remove
        Assert.True(File.Exists(Path.Combine(_destination, "Data", "b.bin")));
    }

    [Fact]
    public async Task CancellingStopsWithoutAskingAnotherProvider()
    {
        var first = new FakeProvider("first", deliver: ["Data/a.bin"], outcome: ArchiveDownloadOutcome.Canceled);
        var last = new FakeProvider("last", deliver: ArchiveFiles);

        var result = await InstallAsync(CreateClient(first, last));

        Assert.True(result.Canceled);
        Assert.False(result.Success);
        Assert.False(last.Downloaded);
    }

    [Fact]
    public async Task OnlyFilesTheInstallWroteOrVerifiedAreStamped()
    {
        // Verified before the install, so it's as the archive has it, but the provider never writes it
        Directory.CreateDirectory(_destination);
        File.WriteAllText(Path.Combine(_destination, "game.exe"), "verified");

        var provider = new FakeProvider("only", deliver: ["Data/a.bin", "game.exe"], recordOnly: ["Data/b.bin"]);

        var result = await InstallAsync(CreateClient(provider), skipFiles: ["game.exe"]);
        Assert.True(result.Success);

        var installed = InstallHistoryHelper.ReadArchiveFiles(_destination, _game.Id, _archiveId).ToDictionary(f => f.Path);

        Assert.Equal(new FileInfo(Path.Combine(_destination, "Data", "a.bin")).Length, installed["Data/a.bin"].Length);
        Assert.NotNull(installed["game.exe"].LastWriteTimeUtc);

        // Recorded but never written (in use, say), so nothing says it matches the archive
        Assert.Null(installed["Data/b.bin"].Length);
    }

    [Fact]
    public void PathsOutsideTheInstallAreRefused()
    {
        var target = new ArchiveInstallTarget(_game, _destination, null, _ => { }, _ => { }, null);

        Assert.Throws<Exceptions.InstallException>(() => target.Resolve("../escape.txt"));
    }

    /// <summary>Writes the files it's given that aren't in place yet, then fails or finishes as told.</summary>
    sealed class FakeProvider(
        string name,
        string[] deliver,
        Exception? then = null,
        ArchiveDownloadOutcome outcome = ArchiveDownloadOutcome.Completed,
        bool offer = true,
        string[]? recordOnly = null) : IArchiveDownloadProvider, IArchiveDownload
    {
        public string Name => name;
        public List<string> Delivered { get; } = [];
        public bool Downloaded { get; private set; }

        public Task<IArchiveDownload?> PrepareAsync(ArchiveDownloadRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<IArchiveDownload?>(offer ? this : null);

        public Task<ArchiveDownloadOutcome> DownloadAsync(ArchiveInstallTarget target, CancellationToken cancellationToken)
        {
            Downloaded = true;

            foreach (var path in deliver)
            {
                if (target.IsInPlace(path))
                {
                    target.Record(path, "0");
                    continue;
                }

                var staged = Path.Combine(Path.GetTempPath(), "LANCommander.SDK.Tests", Guid.NewGuid().ToString("N"));
                File.WriteAllText(staged, path);

                target.PlaceFile(path, "ABCD", staged, new FileInfo(staged).Length, DateTime.Now);
                Delivered.Add(path);
            }

            foreach (var path in recordOnly ?? [])
                target.Record(path, "0");

            if (then != null)
                throw then;

            return Task.FromResult(outcome);
        }
    }

    sealed class TestSettingsProvider : ISettingsProvider
    {
        public Settings CurrentValue { get; } = new();
        public void Update(Action<Settings> patch) => patch(CurrentValue);
    }
}
