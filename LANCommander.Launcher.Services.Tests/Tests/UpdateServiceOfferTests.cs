using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using LANCommander.SDK.Updating;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>Which server's launcher update the launcher offers, across "no update" answers and server switches.</summary>
public class UpdateServiceOfferTests
{
    private static readonly Uri ServerA = new("http://server-a:1337");
    private static readonly Uri ServerB = new("http://server-b:1337");

    private readonly Mock<IConnectionClient> _connection = new();
    private Uri _server = ServerA;
    private readonly Queue<CheckForUpdateResponse?> _answers = new();
    private int _checks;

    private UpdateService CreateSubject()
    {
        _connection.Setup(c => c.HasServerAddress()).Returns(true);
        _connection.Setup(c => c.GetServerAddress()).Returns(() => _server);

        return new UpdateService(NullLogger<UpdateService>.Instance, launcherClient: null!, settingsProvider: null!, _connection.Object)
        {
            InstallationOverride = new UpdateInstallation("C:/Launcher", "C:/Launcher/LANCommander.Launcher.exe", UpdatePackageKind.Archive, false),
            Check = (_, _) =>
            {
                _checks++;
                return Task.FromResult(_answers.Dequeue());
            },
        };
    }

    private static CheckForUpdateResponse Offer(string sha256) =>
        new() { UpdateAvailable = true, Version = "999.0.0", Sha256 = sha256 };

    [Fact]
    public async Task A_no_update_answer_withdraws_the_earlier_offer()
    {
        var updates = CreateSubject();
        _answers.Enqueue(Offer("aaaa"));
        _answers.Enqueue(new CheckForUpdateResponse { UpdateAvailable = false });

        await updates.CheckForUpdateAsync();
        updates.IsUpdateAvailable.ShouldBeTrue();

        await updates.CheckForUpdateAsync();

        updates.AvailableUpdate.ShouldBeNull();
        updates.IsUpdateAvailable.ShouldBeFalse();
    }

    [Fact]
    public async Task An_unreachable_server_keeps_the_offer_it_made()
    {
        var updates = CreateSubject();
        _answers.Enqueue(Offer("aaaa"));
        _answers.Enqueue(null);

        await updates.CheckForUpdateAsync();
        await updates.CheckForUpdateAsync();

        updates.AvailableUpdate!.Sha256.ShouldBe("aaaa");
    }

    [Fact]
    public async Task Switching_servers_drops_the_old_offer_and_asks_the_new_server_once_connected()
    {
        var updates = CreateSubject();
        _answers.Enqueue(Offer("aaaa"));
        await updates.CheckForUpdateAsync();

        _server = ServerB;
        _connection.Raise(c => c.OnServerAddressChanged += null, EventArgs.Empty);

        // Server A's checksum would never match server B's file
        updates.AvailableUpdate.ShouldBeNull();

        _answers.Enqueue(Offer("bbbb"));
        _connection.Raise(c => c.OnConnect += null, EventArgs.Empty);

        updates.AvailableUpdate!.Sha256.ShouldBe("bbbb");

        // Later connections to the same server don't ask again
        _connection.Raise(c => c.OnConnect += null, EventArgs.Empty);
        _checks.ShouldBe(2);
    }

    [Fact]
    public async Task Resolving_the_same_server_again_keeps_its_offer()
    {
        var updates = CreateSubject();
        _answers.Enqueue(Offer("aaaa"));
        await updates.CheckForUpdateAsync();

        _server = new Uri("http://SERVER-A:1337/");
        _connection.Raise(c => c.OnServerAddressChanged += null, EventArgs.Empty);
        _connection.Raise(c => c.OnConnect += null, EventArgs.Empty);

        updates.AvailableUpdate!.Sha256.ShouldBe("aaaa");
        _checks.ShouldBe(1);
    }

    [Fact]
    public async Task An_answer_from_the_server_left_behind_is_ignored()
    {
        _ = CreateSubject();
        var answer = new TaskCompletionSource<CheckForUpdateResponse?>();
        var slow = new UpdateService(NullLogger<UpdateService>.Instance, null!, null!, _connection.Object)
        {
            InstallationOverride = new UpdateInstallation("C:/Launcher", "C:/Launcher/LANCommander.Launcher.exe", UpdatePackageKind.Archive, false),
            Check = (_, _) => answer.Task,
        };

        var check = slow.CheckForUpdateAsync();
        _server = ServerB;
        answer.SetResult(Offer("aaaa"));
        await check;

        slow.AvailableUpdate.ShouldBeNull();
    }
}
