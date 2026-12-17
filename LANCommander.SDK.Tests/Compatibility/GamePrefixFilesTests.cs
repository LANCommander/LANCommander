using System;
using System.IO;
using System.Linq;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Helpers;

namespace LANCommander.SDK.Tests.Compatibility;

/// <summary>
/// A game's own WINE prefix sits in its install directory, and links its drive Z: to / and itself to
/// itself. Walking, cleaning up and moving the game's files must never follow those links.
/// </summary>
public class GamePrefixFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("game-prefix").FullName;

    private string Game => Path.Combine(_root, "Game");
    private string Outside => Path.Combine(_root, "Outside");

    public GamePrefixFilesTests()
    {
        Directory.CreateDirectory(Path.Combine(Game, "Data"));
        File.WriteAllText(Path.Combine(Game, "Game.exe"), "");
        File.WriteAllText(Path.Combine(Game, "Data", "save.sav"), "");

        // Stands in for /: somewhere outside the game, with an empty directory nothing may delete
        Directory.CreateDirectory(Path.Combine(Outside, "Empty"));
        File.WriteAllText(Path.Combine(Outside, "other.sav"), "");

        var prefix = Path.Combine(Game, WineEnvironment.GamePrefixDirectoryName);
        Directory.CreateDirectory(Path.Combine(prefix, "drive_c", "users"));
        Directory.CreateDirectory(Path.Combine(prefix, "dosdevices"));
        File.WriteAllText(Path.Combine(prefix, "drive_c", "users", "prefix.sav"), "");
        Directory.CreateSymbolicLink(Path.Combine(prefix, "dosdevices", "z:"), Outside);
        Directory.CreateSymbolicLink(Path.Combine(prefix, "dosdevices", "c:"), "../drive_c");
        Directory.CreateSymbolicLink(Path.Combine(prefix, "pfx"), ".");
        // A Linux game's library link
        File.CreateSymbolicLink(Path.Combine(Game, "libgame.so"), "Game.exe");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [LinuxFact]
    public void WalkingTheGamesFilesLeavesOutItsPrefixAndFollowsNoLinks()
    {
        var files = DirectoryHelper.EnumerateFilesWithoutFollowingLinks(Game, WineEnvironment.NotGameFiles)
            .Select(f => Path.GetRelativePath(Game, f))
            .OrderBy(f => f)
            .ToList();

        Assert.Equal(["Data/save.sav", "Game.exe", "libgame.so"], files);
    }

    [LinuxFact]
    public void WalkingThePrefixItselfFollowsNoLinks()
    {
        var files = DirectoryHelper.EnumerateFilesWithoutFollowingLinks(Path.Combine(Game, WineEnvironment.GamePrefixDirectoryName)).ToList();

        Assert.Single(files);
        Assert.EndsWith("prefix.sav", files[0]);
    }

    [LinuxFact]
    public void DeletingEmptyDirectoriesStaysInTheGame()
    {
        Directory.CreateDirectory(Path.Combine(Game, "EmptyToo"));

        DirectoryHelper.DeleteEmptyDirectories(Game);

        Assert.False(Directory.Exists(Path.Combine(Game, "EmptyToo")));
        Assert.True(Directory.Exists(Path.Combine(Outside, "Empty")));
    }

    [LinuxFact]
    public void MovingTheGameRecreatesItsLinks()
    {
        var moved = Path.Combine(_root, "Moved");
        var (directories, files, links) = DirectoryHelper.GetTreeWithoutFollowingLinks(Game);

        foreach (var directory in directories)
            Directory.CreateDirectory(Path.Combine(moved, Path.GetRelativePath(Game, directory)));

        foreach (var file in files)
            File.Copy(file.FullName, Path.Combine(moved, Path.GetRelativePath(Game, file.FullName)));

        foreach (var link in links)
            DirectoryHelper.CopyLink(link, Game, moved);

        var prefix = Path.Combine(moved, WineEnvironment.GamePrefixDirectoryName);

        Assert.Equal(Outside, new DirectoryInfo(Path.Combine(prefix, "dosdevices", "z:")).LinkTarget);
        Assert.Equal("../drive_c", new DirectoryInfo(Path.Combine(prefix, "dosdevices", "c:")).LinkTarget);
        Assert.Equal(".", new DirectoryInfo(Path.Combine(prefix, "pfx")).LinkTarget);
        Assert.Equal("Game.exe", new FileInfo(Path.Combine(moved, "libgame.so")).LinkTarget);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(moved, WineEnvironment.GamePrefixDirectoryName, "drive_c", "users")).Where(e => e.EndsWith("other.sav")));
    }
}
