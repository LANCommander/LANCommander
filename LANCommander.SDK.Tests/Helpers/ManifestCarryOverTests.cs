using LANCommander.SDK.Helpers;
using ManifestGame = LANCommander.SDK.Models.Manifest.Game;
using ManifestRedistributable = LANCommander.SDK.Models.Manifest.Redistributable;

namespace LANCommander.SDK.Tests.Helpers;

/// <summary>
/// A manifest refreshed from the server takes the server's config (option schemas, redistributables and the
/// game's values for their options) but keeps the player's own values, which the server never sends.
/// </summary>
public class ManifestCarryOverTests
{
    [Fact]
    public void Player_values_are_kept_and_server_config_is_taken()
    {
        var redistributableId = Guid.NewGuid();

        var existing = new ManifestGame
        {
            Id = Guid.NewGuid(),
            OptionSchema = "old",
            Options = new() { ["Video.Width"] = "1920" },
            RedistributableOptions = new() { [redistributableId] = new() { ["Fps"] = "60" } },
            Redistributables = [new ManifestRedistributable { Id = redistributableId, OptionSchema = "old", Options = new() { ["Fps"] = "30" } }],
        };

        var incoming = new ManifestGame
        {
            Id = existing.Id,
            OptionSchema = "new",
            Redistributables = [new ManifestRedistributable { Id = redistributableId, OptionSchema = "new", Options = new() { ["Fps"] = "144" } }],
        };

        ManifestHelper.CarryOverLocalOptions(incoming, existing);

        Assert.Equal("new", incoming.OptionSchema);
        Assert.Equal("1920", incoming.Options["Video.Width"]);
        Assert.Equal("60", incoming.RedistributableOptions[redistributableId]["Fps"]);

        var redistributable = Assert.Single(incoming.Redistributables);
        Assert.Equal("new", redistributable.OptionSchema);
        Assert.Equal("144", redistributable.Options["Fps"]);
    }

    [Fact]
    public void Nothing_to_carry_over_leaves_the_incoming_manifest_alone()
    {
        var incoming = new ManifestGame { Id = Guid.NewGuid(), Options = new() { ["A"] = "1" } };

        ManifestHelper.CarryOverLocalOptions(incoming, null);
        ManifestHelper.CarryOverLocalOptions(incoming, new ManifestGame { Id = incoming.Id });

        Assert.Equal("1", incoming.Options["A"]);
        Assert.Empty(incoming.RedistributableOptions);
    }
}
