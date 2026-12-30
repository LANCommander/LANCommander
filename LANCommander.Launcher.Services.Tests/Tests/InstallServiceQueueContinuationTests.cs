using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Text;
using System.Text.Json;
using LANCommander.Launcher.Data;
using LANCommander.Launcher.Models;
using LANCommander.Launcher.Services.Tests.Helpers;
using LANCommander.SDK;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Models;
using LANCommander.SDK.Plugins;
using LANCommander.SDK.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace LANCommander.Launcher.Services.Tests.Tests;

/// <summary>
/// However an item ends (installed, failed, canceled or skipped) the queue has to move on to the next one, and no
/// item may be left looking active: an item stuck in Starting stops every later addition from starting the queue.
/// </summary>
public sealed class InstallServiceQueueContinuationTests : IDisposable
{
    private static readonly Guid CanceledGameId = Guid.NewGuid();
    private static readonly Guid UnknownGameId = Guid.NewGuid();
    private static readonly Guid OtherUnknownGameId = Guid.NewGuid();
    private static readonly Guid ErroringGameId = Guid.NewGuid();
    private static readonly Guid NotLocalGameId = Guid.NewGuid();

    private readonly DbContextOptions _databaseOptions =
        new DbContextOptionsBuilder().UseInMemoryDatabase($"InstallServiceQueueContinuation-{Guid.NewGuid()}").Options;

    private readonly HttpClient _httpClient;
    private readonly AuthenticationSession _session;
    private readonly ApiRequestFactory _requests;
    private readonly ISettingsProvider _settings;
    private ServiceProvider? _services;

    public InstallServiceQueueContinuationTests()
    {
        using (var context = new DatabaseContext(NullLoggerFactory.Instance, _databaseOptions))
        {
            context.Games!.AddRange(
                GameFactory.Make("Canceled", CanceledGameId),
                GameFactory.Make("Unknown", UnknownGameId),
                GameFactory.Make("Other unknown", OtherUnknownGameId),
                GameFactory.Make("Erroring", ErroringGameId));

            context.SaveChanges();
        }

        var settings = TestSettingsProvider.Create();
        settings.CurrentValue.Authentication.ServerAddress = new Uri("https://server.test");
        settings.CurrentValue.Authentication.Token = new AuthToken
        {
            AccessToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(expires: DateTime.UtcNow.AddHours(1))),
            RefreshToken = "refresh-token",
            Expiration = DateTime.UtcNow.AddHours(1),
        };

        var tokens = new Mock<ITokenProvider>();
        tokens.Setup(p => p.GetToken()).Returns(() => settings.CurrentValue.Authentication.Token);

        _httpClient = new HttpClient(new ServerHandler());
        _session = new AuthenticationSession(tokens.Object, settings, NullLogger<AuthenticationSession>.Instance);
        _requests = new ApiRequestFactory(_httpClient, tokens.Object, settings, _session);
        _settings = settings;
    }

    public void Dispose()
    {
        _services?.Dispose();
        _session.Dispose();
        _httpClient.Dispose();
    }

    [Fact]
    public async Task A_game_the_server_does_not_know_fails_and_the_queue_moves_on()
    {
        var subject = CreateSubject();
        var unknown = QueueGame(subject, UnknownGameId);
        var otherUnknown = QueueGame(subject, OtherUnknownGameId);

        await subject.Next();

        unknown.Status.ShouldBe(InstallStatus.Failed);
        otherUnknown.Status.ShouldBe(InstallStatus.Failed);
    }

    [Fact]
    public async Task A_tool_that_cannot_be_fetched_fails_instead_of_staying_active_and_the_queue_moves_on()
    {
        var subject = CreateSubject();

        // Add promotes the first item to Starting before processing it
        var tool = new InstallQueueTool(new Tool { Id = Guid.NewGuid(), Name = "Unreachable tool" }) { Status = InstallStatus.Starting };
        subject.Queue.Add(tool);
        var game = QueueGame(subject, UnknownGameId);

        await subject.Next();

        tool.Status.ShouldBe(InstallStatus.Failed);
        game.Status.ShouldBe(InstallStatus.Failed);
        subject.Queue.ShouldNotContain(i => i.State);
    }

    [Fact]
    public async Task A_canceled_install_leaves_with_the_items_queued_for_it_and_the_queue_moves_on()
    {
        var subject = CreateSubject();

        var canceled = QueueGame(subject, CanceledGameId);
        canceled.Tasks = [new InstallTaskDefinition { Type = InstallTaskType.DownloadAndExtract, Title = "Download", IsCritical = true }];
        await canceled.CancellationToken.CancelAsync();

        var redistributable = new DownloadQueueRedistributable(new Redistributable { Id = Guid.NewGuid(), Name = "Runtime" }) { DependsOnId = CanceledGameId };
        var tool = new InstallQueueTool(new Tool { Id = Guid.NewGuid(), Name = "Tool" }) { DependsOnId = CanceledGameId };
        subject.Queue.Add(redistributable);
        subject.Queue.Add(tool);

        var next = QueueGame(subject, UnknownGameId);

        await subject.Next();

        // Without the canceled game they'd be treated as ready to install
        subject.Queue.ShouldBe([next]);
        next.Status.ShouldBe(InstallStatus.Failed);
    }

    [Fact]
    public async Task Every_way_a_game_fails_is_reported()
    {
        var subject = CreateSubject();
        var reported = new List<(Guid Id, string Title)>();

        subject.OnInstallFail += game =>
        {
            reported.Add((game.Id, game.Title));
            return Task.CompletedTask;
        };

        // The server doesn't have it; the server errors; it isn't in the local database and can't be imported
        var unknown = QueueGame(subject, UnknownGameId);
        var erroring = QueueGame(subject, ErroringGameId);
        var notLocal = QueueGame(subject, NotLocalGameId);

        await subject.Next();

        new[] { unknown, erroring, notLocal }.ShouldAllBe(i => i.Status == InstallStatus.Failed);

        // Reported with the local game where there is one, otherwise with what the queue knows of it
        reported.ShouldBe([(UnknownGameId, "Unknown"), (ErroringGameId, "Erroring"), (NotLocalGameId, notLocal.Title)]);
    }

    [Fact]
    public async Task A_queue_listener_that_throws_does_not_fail_the_install_it_hears_about_and_the_queue_moves_on()
    {
        var subject = CreateSubject();

        var redistributable = new DownloadQueueRedistributable(new Redistributable { Id = Guid.NewGuid(), Name = "Runtime" });
        subject.Queue.Add(redistributable);
        var game = QueueGame(subject, UnknownGameId);

        // A listener breaks while the redistributable is being started. It used to throw into the install and fail it;
        // the install doesn't depend on who is listening.
        var thrown = false;
        subject.OnQueueChanged += () =>
        {
            if (!thrown && redistributable.Status == InstallStatus.Downloading)
            {
                thrown = true;
                throw new InvalidOperationException("Listener failed");
            }

            return Task.CompletedTask;
        };

        await subject.Next();

        thrown.ShouldBeTrue();
        redistributable.Status.ShouldBe(InstallStatus.Complete);
        game.Status.ShouldBe(InstallStatus.Failed);
        subject.Queue.ShouldNotContain(i => i.State);
    }

    [Fact]
    public async Task A_failure_handler_that_throws_does_not_stop_the_others_or_the_queue()
    {
        var subject = CreateSubject();
        var unknown = QueueGame(subject, UnknownGameId);
        var otherUnknown = QueueGame(subject, OtherUnknownGameId);
        var reported = new List<Guid>();

        subject.OnInstallFail += _ => throw new InvalidOperationException("handler broke");
        subject.OnInstallFail += game =>
        {
            reported.Add(game.Id);
            return Task.CompletedTask;
        };

        await subject.Next();

        // Every handler hears about each failure, and the queue goes on to the next game
        reported.ShouldBe([UnknownGameId, OtherUnknownGameId]);
        unknown.Status.ShouldBe(InstallStatus.Failed);
        otherUnknown.Status.ShouldBe(InstallStatus.Failed);
    }

    [Fact]
    public async Task A_handler_that_fails_later_is_logged_rather_than_lost()
    {
        var logger = new ErrorLog();
        var subject = CreateSubject(logger);
        QueueGame(subject, UnknownGameId);
        var handlerFails = new TaskCompletionSource();

        subject.OnInstallFail += async _ =>
        {
            await handlerFails.Task;
            throw new InvalidOperationException("handler broke later");
        };

        await subject.Next();
        handlerFails.SetResult();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!logger.Errors.Any(e => e.Message == "handler broke later") && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        logger.Errors.ShouldContain(e => e.Message == "handler broke later");
    }

    private sealed class ErrorLog : Microsoft.Extensions.Logging.ILogger<InstallService>
    {
        public System.Collections.Concurrent.ConcurrentBag<Exception> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception != null)
                Errors.Add(exception);
        }
    }

    private static InstallQueueGame QueueGame(InstallService subject, Guid id)
    {
        var item = new InstallQueueGame(new Game { Id = id, Title = id.ToString() });
        subject.Queue.Add(item);

        return item;
    }

    private InstallService CreateSubject(Microsoft.Extensions.Logging.ILogger<InstallService>? logger = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new DatabaseContext(NullLoggerFactory.Instance, _databaseOptions));
        services.AddScoped(provider => new GameService(
            provider.GetRequiredService<DatabaseContext>(), NullLogger<GameService>.Instance,
            null!, null!, null!, null!, null!, null!, null!, null!, null!));
        services.AddScoped(provider => new ToolService(NullLogger<ToolService>.Instance, provider.GetRequiredService<DatabaseContext>()));
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var eventBus = new PluginEventBus(NullLogger<PluginEventBus>.Instance);
        var connection = new Mock<IConnectionClient>();
        connection.Setup(c => c.IsConnected()).Returns(true);

        var toolClient = new ToolClient(NullLogger<ToolClient>.Instance, _settings, _requests, null!);
        var redistributableClient = new RedistributableClient(NullLogger<RedistributableClient>.Instance, _settings, _requests, null!, null!);
        var gameClient = new GameClient(
            NullLogger<GameClient>.Instance, _requests, null!, null!, _settings, connection.Object,
            redistributableClient, null!, null!, null!, toolClient, eventBus, []);

        return new InstallService(
            logger ?? NullLogger<InstallService>.Instance, _services.GetRequiredService<IServiceScopeFactory>(), gameClient,
            redistributableClient, toolClient, null!, eventBus);
    }

    /// <summary>
    /// Knows only the game being canceled and errors for one other; answers <c>null</c> for any other game, as the server does for one it
    /// doesn't have, and fails every tool request.
    /// </summary>
    private sealed class ServerHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var segments = request.RequestUri!.AbsolutePath.Trim('/').Split('/');

            var response = segments switch
            {
                ["api", "Games", var id] when Guid.Parse(id) == CanceledGameId => Json(new Game { Id = CanceledGameId, Title = "Canceled" }),
                ["api", "Games", var id] when Guid.Parse(id) == ErroringGameId => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                ["api", "Games", _] => Json<Game?>(null),
                _ => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            };

            return Task.FromResult(response);
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json"),
        };
    }
}
