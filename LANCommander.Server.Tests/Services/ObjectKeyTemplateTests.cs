using LANCommander.Server.Services.Storage;
using Shouldly;

namespace LANCommander.Server.Tests.Services;

public class ObjectKeyTemplateTests
{
    static Dictionary<string, object?> Tokens(params (string Name, object? Value)[] tokens) =>
        tokens.ToDictionary(t => t.Name, t => t.Value);

    [Fact]
    public void RendersTokensIntoAPath()
    {
        var key = ObjectKeyTemplate.Render(
            "Uploads/{Game.Title}/{Game.Version}/{Archive.Version}.zip",
            Tokens(("Game.Title", "Doom"), ("Game.Version", "1.9"), ("Archive.Version", "1.9.1")));

        key.ShouldBe("Uploads/Doom/1.9/1.9.1.zip");
    }

    [Fact]
    public void TokenNamesAreCaseInsensitive()
    {
        ObjectKeyTemplate.Render("{game.title}.zip", Tokens(("Game.Title", "Quake"))).ShouldBe("Quake.zip");
    }

    [Fact]
    public void ReplacesCharactersThatArentAllowedInFileNames()
    {
        ObjectKeyTemplate.Render("{Game.Title}.zip", Tokens(("Game.Title", "Half-Life 2: Episode <One>?")))
            .ShouldBe("Half-Life 2_ Episode _One__.zip");
    }

    [Fact]
    public void ATokenValueCantAddOrClimbFolders()
    {
        ObjectKeyTemplate.Render("Games/{Game.Title}/file.zip", Tokens(("Game.Title", "../../etc/passwd")))
            .ShouldBe("Games/.._.._etc_passwd/file.zip");

        ObjectKeyTemplate.Render("Games/{Game.Title}/file.zip", Tokens(("Game.Title", "..")))
            .ShouldBe("Games/file.zip");
    }

    [Fact]
    public void DropsFoldersThatComeOutEmpty()
    {
        ObjectKeyTemplate.Render("Games/{Game.Title}/{Game.Version}/{Archive.Id}.zip", Tokens(("Game.Title", "Doom"), ("Archive.Id", "abc")))
            .ShouldBe("Games/Doom/abc.zip");
    }

    [Fact]
    public void FormatsDates()
    {
        var tokens = Tokens(("Archive.CreatedOn", new DateTime(2026, 3, 9)));

        ObjectKeyTemplate.Render("{Archive.CreatedOn:yyyy}/{Archive.CreatedOn:MM}/x.zip", tokens).ShouldBe("2026/03/x.zip");
        ObjectKeyTemplate.Render("{Archive.CreatedOn}.zip", tokens).ShouldBe("2026-03-09.zip");
    }

    [Fact]
    public void TrimsTrailingDotsAndSpacesFromFolders()
    {
        ObjectKeyTemplate.Render("{Game.Title}/{Archive.Version}.zip", Tokens(("Game.Title", "Dr. Strangelove."), ("Archive.Version", "1")))
            .ShouldBe("Dr. Strangelove/1.zip");
    }

    [Fact]
    public void AvoidsReservedWindowsNames()
    {
        ObjectKeyTemplate.Render("{Game.Title}/{Archive.Version}.zip", Tokens(("Game.Title", "CON"), ("Archive.Version", "aux")))
            .ShouldBe("_CON/_aux.zip");
    }

    [Fact]
    public void DoubledBracesAreLiteral()
    {
        ObjectKeyTemplate.Render("{{{Game.Title}}}.zip", Tokens(("Game.Title", "Doom"))).ShouldBe("{Doom}.zip");
    }

    [Theory]
    [InlineData("/Games/{Game.Title}.zip")]
    [InlineData("C:/Games/{Game.Title}.zip")]
    [InlineData("Games/../{Game.Title}.zip")]
    [InlineData("Games/{Game.Title")]
    [InlineData("Games/Game.Title}.zip")]
    [InlineData("Games/{}.zip")]
    [InlineData("Games/archive.zip")]
    [InlineData("Games/{Game.Title}?.zip")]
    [InlineData("Games/{Game.Nonsense}.zip")]
    public void RejectsUnusableSchemes(string scheme)
    {
        StorageNamingService.Validate(NamingSchemeTarget.GameArchive, scheme).ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Games/{Game.Title}/{Game.Version}/{Archive.Version}.zip")]
    [InlineData("{Game.Initial}/{Game.SortTitle} ({Game.ReleasedOn:yyyy})/{Archive.Id}.zip")]
    public void AcceptsUsableSchemes(string scheme)
    {
        StorageNamingService.Validate(NamingSchemeTarget.GameArchive, scheme).ShouldBeEmpty();
    }

    [Fact]
    public void GameTokensArentOfferedForRedistributables()
    {
        StorageNamingService.Validate(NamingSchemeTarget.RedistributableArchive, "{Game.Title}.zip").ShouldNotBeEmpty();
        StorageNamingService.Validate(NamingSchemeTarget.RedistributableArchive, "{Redistributable.Name}/{Archive.Version}.zip").ShouldBeEmpty();
    }

    [Fact]
    public void KnowsWhichSchemesAreUnique()
    {
        var identities = StorageNamingService.GetIdentityTokens(NamingSchemeTarget.GameArchive);

        ObjectKeyTemplate.IsUnique("{Game.Title}/{Archive.Id}.zip", identities).ShouldBeTrue();
        ObjectKeyTemplate.IsUnique("{Game.Title}/{Archive.Version}.zip", identities).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Games/Doom/1.0.zip", 1, "Games/Doom/1.0.zip")]
    [InlineData("Games/Doom/1.0.zip", 2, "Games/Doom/1.0 (2).zip")]
    [InlineData("Games/Doom/archive", 3, "Games/Doom/archive (3)")]
    public void AddsNumberedSuffixesBeforeTheExtension(string key, int attempt, string expected)
    {
        ObjectKeyTemplate.WithSuffix(key, attempt).ShouldBe(expected);
    }

    [Fact]
    public void ResolvesKeysInsideTheRootOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "lc-root");

        ObjectKeyTemplate.ResolvePath(root, "Games/Doom/1.0.zip")
            .ShouldBe(Path.Combine(Path.GetFullPath(root), "Games", "Doom", "1.0.zip"));

        ObjectKeyTemplate.ResolvePath(root, Guid.Empty.ToString())
            .ShouldBe(Path.Combine(Path.GetFullPath(root), Guid.Empty.ToString()));

        Should.Throw<InvalidOperationException>(() => ObjectKeyTemplate.ResolvePath(root, "../outside.zip"));
    }

    [Theory]
    [InlineData("image/png", "png")]
    [InlineData("image/jpeg", "jpg")]
    [InlineData("image/webp", "webp")]
    [InlineData("image/vnd.microsoft.icon", "ico")]
    [InlineData("image/svg+xml", "svg")]
    [InlineData("video/mp4", "mp4")]
    [InlineData("application/x-whatever", "whatever")]
    [InlineData(null, "")]
    public void PicksExtensionsForMimeTypes(string? mimeType, string expected)
    {
        StorageNamingService.GetExtension(mimeType).ShouldBe(expected);
    }
}
