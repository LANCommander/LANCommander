using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LANCommander.Launcher.Fixtures;
using LANCommander.Launcher.Services;
using LANCommander.Launcher.Services.Extensions;
using LANCommander.Launcher.Services.Platform;
using LANCommander.Launcher.ViewModels;
using LANCommander.SDK.Abstractions;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Exceptions;
using LANCommander.SDK.Extensions;
using LANCommander.SDK.Factories;
using LANCommander.SDK.Models;
using LANCommander.SDK.Providers;
using LANCommander.SDK.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Notify.NET.Abstractions;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

public class AuthenticationRecoveryTests
{
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Unreachable_saved_server_opens_the_cached_library_without_authenticating(
        bool respondsToPing, bool failsDiscovery)
    {
        await using var fixture = new RecoveryFixture();
        fixture.Connection.ServerOnline = respondsToPing;
        fixture.Connection.FailDiscovery = failsDiscovery;

        await fixture.ViewModel.InitializeAsync();

        Assert.Same(fixture.ViewModel.ShellViewModel, fixture.ViewModel.CurrentView);
        Assert.True(fixture.ViewModel.ShellViewModel.IsOfflineMode);
        Assert.True(fixture.ViewModel.ShellViewModel.LibraryViewModel.IsOfflineMode);
        Assert.True(fixture.Connection.IsOfflineMode());
        Assert.True(fixture.Connection.Disconnected);
        Assert.Equal(respondsToPing ? 1 : 0, fixture.Connection.DiscoveryAttempts);
        Assert.Equal(0, fixture.Handler.RequestCount);
    }

    [AvaloniaFact]
    public async Task Starting_offline_signs_in_once_the_server_answers()
    {
        await using var fixture = new RecoveryFixture();
        var keepAlive = fixture.Services.GetRequiredService<KeepAliveService>();
        keepAlive.PingInterval = TimeSpan.FromMilliseconds(20);
        fixture.Connection.ServerOnline = false;

        await fixture.ViewModel.InitializeAsync();

        Assert.True(fixture.ViewModel.ShellViewModel.IsOfflineMode);
        Assert.True(keepAlive.IsWaitingForServer);
        Assert.Equal(0, fixture.Connection.DiscoveryAttempts);

        fixture.Connection.ServerOnline = true;

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (fixture.Connection.DiscoveryAttempts == 0 && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        // Signing back in starts by re-resolving the saved server.
        Assert.True(fixture.Connection.DiscoveryAttempts > 0);
    }

    [AvaloniaFact]
    public async Task Signing_in_again_leaves_the_previous_sessions_views_behind()
    {
        await using var fixture = new RecoveryFixture();
        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();
        var shell = fixture.ViewModel.ShellViewModel;
        var oldChat = shell.Chat;
        var oldQueue = shell.DownloadQueue;
        var packagingListeners = fixture.PackagingSession.Listeners;
        Assert.True(packagingListeners > 0);

        // Every later sign-in rebuilds the shell's views like this.
        await shell.InitializeAsync();
        Assert.Equal(packagingListeners, fixture.PackagingSession.Listeners);
        Assert.NotSame(oldChat, shell.Chat);
        Assert.NotSame(oldQueue, shell.DownloadQueue);

        // Chat reads the signed-in user from the token; this fixture's token doesn't name one.
        fixture.Services.GetRequiredService<ITokenProvider>().SetToken(new AuthToken
        {
            AccessToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                claims: [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())])),
        });

        var chatClient = (ChatClient)fixture.Services.GetRequiredService<IChatClient>();
        await chatClient.AddedToThreadAsync(new ChatThread { Id = Guid.NewGuid(), Participants = [] });

        var installService = fixture.Services.GetRequiredService<InstallService>();
        installService.Queue.Add(new Launcher.Models.InstallQueueGame(new Game { Id = Guid.NewGuid(), Title = "Queued" })
        {
            Status = InstallStatus.Queued,
        });

        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.Single(shell.Chat.Threads);
        Assert.Single(shell.DownloadQueue.QueueItems);
        Assert.Empty(oldChat.Threads);
        Assert.Empty(oldQueue.QueueItems);
    }

    [AvaloniaFact]
    public async Task Unreachable_saved_server_without_credentials_shows_offline_login()
    {
        await using var fixture = new RecoveryFixture(hasCredentials: false);
        fixture.Connection.ServerOnline = false;

        await fixture.ViewModel.InitializeAsync();

        Assert.Same(fixture.ViewModel.LoginViewModel, fixture.ViewModel.CurrentView);
        Assert.True(fixture.ViewModel.LoginViewModel.IsServerOffline);
        Assert.Equal(fixture.Connection.GetServerAddress().ToString(), fixture.ViewModel.LoginViewModel.ServerAddress);
        Assert.Equal(0, fixture.Connection.DiscoveryAttempts);
        Assert.Equal(0, fixture.Handler.RequestCount);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Always_showing_profile_selection_opens_sign_in_instead_of_the_stored_session(bool serverOnline)
    {
        await using var fixture = new RecoveryFixture(alwaysShowProfileSelection: true);
        fixture.Connection.ServerOnline = serverOnline;
        // The server redirects to its provider: no browser, and no waiting out the sign-in
        var login = ProviderReadyLogin(fixture);
        login.ProviderSignInTimeout = TimeSpan.FromMilliseconds(100);

        await fixture.ViewModel.InitializeAsync();

        Assert.Same(fixture.ViewModel.LoginViewModel, fixture.ViewModel.CurrentView);
        Assert.False(fixture.ViewModel.IsShellActive);
        Assert.Equal(!serverOnline, fixture.ViewModel.LoginViewModel.IsServerOffline);
        // The stored session is never tried, so nothing asks the server to refresh it
        Assert.DoesNotContain("/api/Auth/Refresh", fixture.Handler.Paths);
    }

    [AvaloniaFact]
    public async Task Missing_saved_server_opens_adding_a_profile_without_a_connection_attempt()
    {
        await using var fixture = new RecoveryFixture(hasServer: false);

        await fixture.ViewModel.InitializeAsync();

        Assert.Same(fixture.ViewModel.LoginViewModel, fixture.ViewModel.CurrentView);
        Assert.True(fixture.ViewModel.LoginViewModel.IsAddingProfile);
        Assert.Equal(0, fixture.Connection.PingAttempts);
        Assert.Equal(0, fixture.Connection.DiscoveryAttempts);
    }

    [AvaloniaFact]
    public async Task Startup_does_not_enter_the_shell_when_the_rpc_connection_has_an_expired_session()
    {
        await using var fixture = new RecoveryFixture();
        Assert.True(fixture.Connection.IsConnected());

        await fixture.ViewModel.InitializeAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.Same(fixture.ViewModel.LoginViewModel, fixture.ViewModel.CurrentView);
        Assert.False(fixture.ViewModel.IsShellActive);
        Assert.True(fixture.ViewModel.LoginViewModel.HasError);
        Assert.Contains("session has expired", fixture.ViewModel.LoginViewModel.StatusMessage);
    }

    [AvaloniaFact]
    public async Task Expiry_returns_to_sign_in_and_keeps_the_external_provider_button_available()
    {
        await using var fixture = new RecoveryFixture();
        fixture.ViewModel.CurrentView = fixture.ViewModel.ShellViewModel;
        fixture.ViewModel.LoginViewModel.Password = "old-password";
        fixture.ViewModel.LoginViewModel.AutoRedirectToProvider = true;

        await Assert.ThrowsAsync<AuthFailedException>(() =>
            fixture.Requests.Create().UseAuthenticationToken().UseRoute("/api/Depot").GetAsync<string[]>());
        Dispatcher.UIThread.RunJobs();

        var login = fixture.ViewModel.LoginViewModel;
        Assert.Same(login, fixture.ViewModel.CurrentView);
        Assert.False(fixture.ViewModel.IsShellActive);
        Assert.True(login.HasError);
        Assert.Equal("Your session has expired. Please sign in again.", login.StatusMessage);
        Assert.Equal(string.Empty, login.Password);
        // The server only has its provider, so the form offers that button rather than a username
        Assert.True(login.ShowProviderOnly || login.ShowProviderStep);
        Assert.False(login.AutoRedirectToProvider);
        Assert.True(fixture.Connection.Disconnected);
    }

    [AvaloniaFact]
    public async Task Going_offline_disconnects_and_switches_the_client_to_offline_mode()
    {
        await using var fixture = new RecoveryFixture();
        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();

        // Back online: the shell and its views are up, and the client is connected.
        var shell = fixture.ViewModel.ShellViewModel;
        shell.SetOfflineMode(false);
        shell.LibraryViewModel.IsOfflineMode = false;
        fixture.Connection.ComeBackOnline();
        fixture.Services.GetRequiredService<KeepAliveService>().StopWaiting(); // connecting ends the wait

        await shell.GoOfflineCommand.ExecuteAsync(null);

        Assert.True(shell.IsOfflineMode);
        Assert.True(shell.LibraryViewModel.IsOfflineMode);
        Assert.True(fixture.Connection.Disconnected);
        Assert.True(fixture.Connection.IsOfflineMode());
    }

    [AvaloniaFact]
    public async Task Losing_the_server_goes_offline_and_signs_back_in_once_it_answers()
    {
        await using var fixture = new RecoveryFixture();
        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();

        // Online, as after a normal sign-in.
        var shell = fixture.ViewModel.ShellViewModel;
        shell.SetOfflineMode(false);
        shell.LibraryViewModel.IsOfflineMode = false;
        fixture.Connection.ComeBackOnline();
        fixture.Services.GetRequiredService<KeepAliveService>().StopWaiting(); // connecting ends the wait
        var keepAlive = fixture.Services.GetRequiredService<KeepAliveService>();
        keepAlive.PingInterval = TimeSpan.FromMilliseconds(20);

        fixture.Connection.ServerOnline = false;
        fixture.Connection.LoseConnection();
        Dispatcher.UIThread.RunJobs();

        Assert.True(shell.IsOfflineMode);
        Assert.True(shell.LibraryViewModel.IsOfflineMode);
        Assert.True(keepAlive.IsWaitingForServer);

        // The server answers again: the shell signs back in. This fixture's stored session is expired, so the
        // server refuses it, and waiting again would not help.
        var discoveriesBefore = fixture.Connection.DiscoveryAttempts;
        fixture.Connection.ServerOnline = true;

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (fixture.Connection.DiscoveryAttempts == discoveriesBefore && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.True(fixture.Connection.DiscoveryAttempts > discoveriesBefore);

        while (shell.IsCheckingConnection && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.False(shell.IsCheckingConnection);
        Assert.False(keepAlive.IsWaitingForServer);
    }

    [AvaloniaFact]
    public async Task Signing_out_clears_what_the_session_showed()
    {
        await using var fixture = new RecoveryFixture();
        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();
        var shell = fixture.ViewModel.ShellViewModel;

        // Unread chat, packaging access and offline mode all belong to the signed-in session.
        shell.ChatUnreadCount = 3;
        shell.CanPackageGames = true;
        Assert.True(shell.IsOfflineMode);

        await shell.LogoutCommand.ExecuteAsync(null);

        Assert.Equal(0, shell.ChatUnreadCount);
        Assert.False(shell.HasUnreadChat);
        Assert.False(shell.CanPackageGames);
        Assert.False(shell.IsOfflineMode);

        // Signing back in as someone else starts with no unread messages of their own.
        shell.ChatUnreadCount = 5;
        await shell.InitializeAsync();
        Assert.Equal(0, shell.ChatUnreadCount);
    }

    [AvaloniaFact]
    public async Task Importing_again_while_an_import_runs_joins_it()
    {
        await using var fixture = new RecoveryFixture();
        var shell = await fixture.SignedInShellAsync();
        var hold = fixture.Handler.HoldLibrary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = shell.ImportInBackgroundAsync();
        await WaitUntil(() => fixture.Handler.LibraryRequests == 1);

        // Coming back online or refreshing while it runs.
        var second = shell.ImportInBackgroundAsync();
        await shell.RefreshCommand.ExecuteAsync(null);
        await Task.Delay(100);

        Assert.Same(first, second);
        Assert.Equal(1, fixture.Handler.LibraryRequests);
        Assert.True(shell.IsSyncing);

        hold.SetResult();
        await first;
        Dispatcher.UIThread.RunJobs();
        Assert.False(shell.IsSyncing);
        Assert.Equal(1, fixture.Handler.LibraryRequests);
    }

    [AvaloniaFact]
    public async Task Going_offline_ends_the_import_so_coming_back_starts_a_fresh_one()
    {
        await using var fixture = new RecoveryFixture();
        var shell = await fixture.SignedInShellAsync();
        var hold = fixture.Handler.HoldLibrary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = shell.ImportInBackgroundAsync();
        await WaitUntil(() => fixture.Handler.LibraryRequests == 1);

        await shell.GoOfflineCommand.ExecuteAsync(null);
        shell.SetOfflineMode(false);

        var second = shell.ImportInBackgroundAsync();
        await WaitUntil(() => fixture.Handler.LibraryRequests == 2);
        Assert.NotSame(first, second);

        hold.SetResult();
        await Task.WhenAll(first, second);
        Dispatcher.UIThread.RunJobs();

        // The abandoned run finishing late doesn't clear the progress of the one that replaced it, nor the reverse.
        Assert.False(shell.IsSyncing);
    }

    [AvaloniaFact]
    public async Task A_failing_refresh_after_an_install_or_library_change_is_logged_not_thrown()
    {
        await using var fixture = new RecoveryFixture();
        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();
        var shell = fixture.ViewModel.ShellViewModel;

        var unhandled = new List<Exception>();
        DispatcherUnhandledExceptionEventHandler capture = (_, e) =>
        {
            unhandled.Add(e.Exception);
            e.Handled = true;
        };
        Dispatcher.UIThread.UnhandledException += capture;

        try
        {
            // Something in the refresh goes wrong (here, the check for the depot browser being open).
            fixture.Navigation.FailCurrentView = true;

            Raise(shell.DownloadQueue, nameof(DownloadQueueViewModel.InstallCompleted), Guid.NewGuid());
            Raise(shell.DownloadQueue, nameof(DownloadQueueViewModel.ToolInstallCompleted), Guid.NewGuid());
            Raise(shell.GameDetailViewModel, nameof(GameDetailViewModel.LibraryChanged), EventArgs.Empty);

            for (var i = 0; i < 20; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.True(fixture.Navigation.CurrentViewFailures >= 2);
            Assert.Empty(unhandled);
        }
        finally
        {
            Dispatcher.UIThread.UnhandledException -= capture;
        }
    }

    [AvaloniaFact]
    public async Task A_library_that_fails_to_load_after_sign_in_returns_to_sign_in_instead_of_crashing()
    {
        await using var fixture = new RecoveryFixture();
        fixture.UseValidSession();
        var unhandled = await CaptureUnhandledAsync(async () =>
        {
            // Loading the shell goes wrong partway (here, opening the library page).
            fixture.Navigation.FailNavigateTo = true;

            Raise(fixture.ViewModel.LoginViewModel, nameof(LoginViewModel.LoginSucceeded), EventArgs.Empty);

            // Loading the shell takes a moment; it fails once it reaches the library page.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (fixture.ViewModel.CurrentView is SplashViewModel && DateTime.UtcNow < deadline)
                await Pump();
        });

        Assert.Empty(unhandled);
        Assert.Same(fixture.ViewModel.LoginViewModel, fixture.ViewModel.CurrentView);
        Assert.True(fixture.ViewModel.LoginViewModel.HasError);
        Assert.Contains("could not be loaded", fixture.ViewModel.LoginViewModel.StatusMessage);
    }

    [AvaloniaFact]
    public async Task Coming_back_online_loads_what_an_offline_start_skipped()
    {
        await using var fixture = new RecoveryFixture();
        fixture.PackagingSession.Supported = true;
        fixture.UseValidSession(LANCommander.SDK.Roles.Administrator);
        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();
        var shell = fixture.ViewModel.ShellViewModel;
        await Pump();

        // Started offline: no packaging, the library page, and nothing asked of the server.
        Assert.True(shell.IsOfflineMode);
        Assert.False(shell.CanPackageGames);
        Assert.True(shell.AreUserLibrariesEnabled);
        Assert.Same(shell.LibraryViewModel, fixture.Navigation.CurrentView);

        // While it was away, the server turned user libraries off.
        fixture.Handler.UserLibrariesEnabled = false;
        fixture.Connection.ComeBackOnline();
        fixture.Services.GetRequiredService<KeepAliveService>().StopWaiting();
        while (fixture.Handler.Paths.TryDequeue(out _)) { }

        await shell.ShowAsOnlineAsync();
        await WaitUntil(() => fixture.Handler.Paths.Contains("/api/Profile"));

        Assert.False(shell.IsOfflineMode);
        Assert.True(shell.CanPackageGames);
        Assert.False(shell.AreUserLibrariesEnabled);
        await WaitUntil(() => ReferenceEquals(shell.DepotViewModel, fixture.Navigation.CurrentView));

        // Going offline again takes packaging away with it.
        await shell.GoOfflineCommand.ExecuteAsync(null);
        Assert.False(shell.CanPackageGames);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Signing_out_shows_a_fresh_sign_in_form(bool sessionExpired)
    {
        await using var fixture = new RecoveryFixture();
        // An expired session also trips the expiry handling during the sign-out call.
        if (!sessionExpired)
            fixture.UseValidSession();
        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();
        var shell = fixture.ViewModel.ShellViewModel;
        var login = fixture.ViewModel.LoginViewModel;

        // What the last sign-in left on the form.
        login.Username = "player";
        login.Password = "secret";
        login.PasswordConfirmation = "secret";
        login.IsRegistering = true;
        login.StatusMessage = "Login successful!";
        login.AuthenticationProviders.Clear();
        while (fixture.Handler.Paths.TryDequeue(out _)) { }

        // The server answers again by the time the player signs out
        fixture.Connection.ServerOnline = true;

        await shell.LogoutCommand.ExecuteAsync(null);
        await WaitUntil(() => login.AuthenticationProviders.Count == 1);
        await Pump();

        Assert.Same(login, fixture.ViewModel.CurrentView);
        // The username is the profile's, not whatever was last typed
        Assert.Equal(login.SelectedProfile?.UserName ?? string.Empty, login.Username);
        Assert.Equal(string.Empty, login.Password);
        Assert.Equal(string.Empty, login.PasswordConfirmation);
        Assert.False(login.IsRegistering);
        Assert.Equal(string.Empty, login.StatusMessage);
        Assert.False(login.HasError);
        Assert.Contains("/api/Auth/AuthenticationProviders", fixture.Handler.Paths);

        // The server redirects to its provider automatically, but not right after signing out.
        Assert.False(login.AutoRedirectToProvider);
        Assert.True(login.ShowProviderOnly || login.ShowProviderStep);
    }

    [AvaloniaFact]
    public async Task A_sign_in_that_fails_without_refusing_the_session_opens_the_library_offline()
    {
        await using var fixture = new RecoveryFixture();
        fixture.UseValidSession();
        fixture.Handler.FailValidation = true;
        var keepAlive = fixture.Services.GetRequiredService<KeepAliveService>();
        keepAlive.PingInterval = TimeSpan.FromMinutes(5); // nothing retries during the test

        await fixture.ViewModel.InitializeAsync();

        // The server answered the ping but errored while checking the stored session: that's not a refusal.
        Assert.Same(fixture.ViewModel.ShellViewModel, fixture.ViewModel.CurrentView);
        Assert.True(fixture.ViewModel.ShellViewModel.IsOfflineMode);
        Assert.True(fixture.Connection.IsOfflineMode());
        Assert.True(keepAlive.IsWaitingForServer);
        Assert.False(fixture.ViewModel.LoginViewModel.HasError);
        keepAlive.StopWaiting();
    }

    [AvaloniaFact]
    public async Task Switching_server_while_waiting_on_a_provider_stops_waiting_without_reporting_a_timeout()
    {
        await using var fixture = new RecoveryFixture();
        var login = ProviderReadyLogin(fixture);
        var provider = new LANCommander.SDK.Models.AuthenticationProvider { Name = "Authentik", Slug = "authentik" };

        var signIn = login.LoginWithProviderCommand.ExecuteAsync(provider);
        await WaitUntil(() => fixture.Handler.TokenRedemptions > 0);
        Assert.True(login.IsWaitingForBrowser);

        // Adding a profile points the form at another server
        login.ShowAddProfile();
        await signIn;
        var redemptions = fixture.Handler.TokenRedemptions;
        await Pump();

        Assert.False(login.HasError);
        Assert.False(login.IsLoading);
        Assert.Equal(string.Empty, login.StatusMessage);
        Assert.Equal(redemptions, fixture.Handler.TokenRedemptions); // stopped asking
    }

    [AvaloniaFact]
    public async Task A_second_provider_sign_in_replaces_the_first_without_the_first_reporting_anything()
    {
        await using var fixture = new RecoveryFixture();
        var login = ProviderReadyLogin(fixture);

        var first = login.LoginWithProviderCommand.ExecuteAsync(new LANCommander.SDK.Models.AuthenticationProvider { Name = "Authentik", Slug = "authentik" });
        await WaitUntil(() => fixture.Handler.TokenRedemptions > 0);

        // The command is busy with the first; the user clicks the other provider (as auto-redirect or a
        // second button would), which goes through the same method.
        var second = login.LoginWithProviderCommand.CanExecute(null)
            ? login.LoginWithProviderCommand.ExecuteAsync(new LANCommander.SDK.Models.AuthenticationProvider { Name = "Discord", Slug = "discord" })
            : InvokeProviderSignIn(login, new LANCommander.SDK.Models.AuthenticationProvider { Name = "Discord", Slug = "discord" });
        await first;
        await Pump();

        // The first ending doesn't put its result over the second, which is still waiting.
        Assert.False(login.HasError);
        Assert.True(login.IsWaitingForBrowser);
        Assert.Equal("discord", login.WaitingProvider?.Slug);

        // Signing out (or the session screen resetting) stops the second quietly too.
        login.ResetForSignIn();
        await second;
        Assert.False(login.IsWaitingForBrowser);
        Assert.False(login.IsLoading);
        Assert.False(login.HasError);
    }

    [AvaloniaFact]
    public async Task A_provider_sign_in_that_runs_out_of_time_says_so()
    {
        await using var fixture = new RecoveryFixture();
        var login = ProviderReadyLogin(fixture);
        login.ProviderSignInTimeout = TimeSpan.FromMilliseconds(100);

        await login.LoginWithProviderCommand.ExecuteAsync(new LANCommander.SDK.Models.AuthenticationProvider { Name = "Authentik", Slug = "authentik" });

        Assert.True(login.HasError);
        Assert.False(login.IsLoading);
        Assert.Contains("timed out", login.StatusMessage);
    }

    [AvaloniaFact]
    public async Task Links_open_one_after_another_in_the_order_they_arrived()
    {
        await using var fixture = new RecoveryFixture();
        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();

        var started = new List<string>();
        var finish = new Dictionary<string, TaskCompletionSource>();
        var links = new LANCommander.Launcher.Services.Protocol.ProtocolRequestHandler(
            fixture.Services, NullLogger<LANCommander.Launcher.Services.Protocol.ProtocolRequestHandler>.Instance)
        {
            Open = (url, _) =>
            {
                started.Add(url);
                return (finish[url] = new TaskCompletionSource()).Task;
            },
        };
        links.Attach(fixture.ViewModel, () => { });

        links.Enqueue("lancommander://a");
        links.Enqueue("lancommander://b");
        await Pump();
        links.Enqueue("lancommander://c");
        await Pump();

        // The first is still on its page or asking which action: the rest wait their turn.
        Assert.Equal(["lancommander://a"], started);

        finish["lancommander://a"].SetResult();
        await WaitUntil(() => started.Count == 2);
        Assert.Equal("lancommander://b", started[1]);

        finish["lancommander://b"].SetResult();
        await WaitUntil(() => started.Count == 3);
        Assert.Equal("lancommander://c", started[2]);
    }

    [AvaloniaFact]
    public async Task Links_wait_while_an_update_downloads_and_open_if_it_fails()
    {
        await using var fixture = new RecoveryFixture();
        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();

        var opened = new List<string>();
        var links = new LANCommander.Launcher.Services.Protocol.ProtocolRequestHandler(
            fixture.Services, NullLogger<LANCommander.Launcher.Services.Protocol.ProtocolRequestHandler>.Instance)
        {
            Open = (url, _) =>
            {
                opened.Add(url);
                return Task.CompletedTask;
            },
        };
        links.Attach(fixture.ViewModel, () => { });
        await Pump();

        links.Paused = true;
        links.Enqueue("lancommander://a");
        await Pump();

        // The library is up, but a link (which may start a game) waits until the update is done with
        Assert.Empty(opened);

        links.Paused = false;
        await WaitUntil(() => opened.Count == 1);
    }

    [AvaloniaFact]
    public async Task Links_waiting_for_sign_in_keep_only_the_latest_few()
    {
        await using var fixture = new RecoveryFixture();
        var opened = new List<string>();
        var links = new LANCommander.Launcher.Services.Protocol.ProtocolRequestHandler(
            fixture.Services, NullLogger<LANCommander.Launcher.Services.Protocol.ProtocolRequestHandler>.Instance)
        {
            Open = (url, _) =>
            {
                opened.Add(url);
                return Task.CompletedTask;
            },
        };
        links.Attach(fixture.ViewModel, () => { });

        // Still starting up (on the splash), so links wait.
        for (var i = 1; i <= 15; i++)
            links.Enqueue($"lancommander://{i}");
        await Pump();
        Assert.Empty(opened);

        fixture.Connection.ServerOnline = false;
        await fixture.ViewModel.InitializeAsync();
        await WaitUntil(() => opened.Count == LANCommander.Launcher.Services.Protocol.ProtocolRequestHandler.MaxPending);
        await Pump();

        Assert.Equal(Enumerable.Range(6, 10).Select(i => $"lancommander://{i}"), opened);
    }

    private static LoginViewModel ProviderReadyLogin(RecoveryFixture fixture)
    {
        var login = fixture.ViewModel.LoginViewModel;
        login.IsServerOffline = false;
        login.OpenBrowser = _ => { };
        login.ProviderPollInterval = TimeSpan.FromMilliseconds(20);
        return login;
    }

    private static Task InvokeProviderSignIn(LoginViewModel login, LANCommander.SDK.Models.AuthenticationProvider provider) =>
        (Task)typeof(LoginViewModel)
            .GetMethod("LoginWithProviderAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(login, [provider])!;

    private static async Task<List<Exception>> CaptureUnhandledAsync(Func<Task> action)
    {
        var unhandled = new List<Exception>();
        DispatcherUnhandledExceptionEventHandler capture = (_, e) =>
        {
            unhandled.Add(e.Exception);
            e.Handled = true;
        };
        Dispatcher.UIThread.UnhandledException += capture;

        try
        {
            await action();
        }
        finally
        {
            Dispatcher.UIThread.UnhandledException -= capture;
        }

        return unhandled;
    }

    private static async Task Pump()
    {
        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }

    private static void Raise<TArgs>(object source, string eventName, TArgs args)
    {
        var field = source.GetType().GetField(eventName,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        ((Delegate?)field.GetValue(source))?.DynamicInvoke(source, args);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private sealed class RecoveryFixture : IAsyncDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly SqliteConnection _database = new("Data Source=:memory:");
        private readonly ServiceProvider _services;
        private readonly AuthenticationSession _session;
        public RecoveryHandler Handler { get; } = new();
        public ConnectedClient Connection { get; } = new();
        public MainWindowViewModel ViewModel { get; }
        public ApiRequestFactory Requests { get; }
        public IServiceProvider Services => _services;
        public CountingPackagingSession PackagingSession { get; } = new();
        public FailingNavigation Navigation { get; } = new();

        public RecoveryFixture(bool hasCredentials = true, bool hasServer = true, bool alwaysShowProfileSelection = false)
        {
            _httpClient = new HttpClient(Handler);
            var settings = new Launcher.Settings.Settings();
            settings.Authentication.ServerAddress = hasServer ? Connection.GetServerAddress() : null!;
            settings.Authentication.Token = hasCredentials ? new AuthToken
            {
                AccessToken = new JwtSecurityTokenHandler().WriteToken(
                    new JwtSecurityToken(expires: DateTime.UtcNow.AddMinutes(-10))),
                RefreshToken = "expired-refresh-token",
                Expiration = DateTime.UtcNow.AddMinutes(-10),
            } : new AuthToken();
            settings.Authentication.AlwaysShowProfileSelection = alwaysShowProfileSelection;
            var inMemorySettings = new InMemorySettings(settings);
            var tokens = new TokenProvider(inMemorySettings);
            _session = new AuthenticationSession(
                tokens, inMemorySettings, NullLogger<AuthenticationSession>.Instance);
            Requests = new ApiRequestFactory(_httpClient, tokens, inMemorySettings, _session);
            var authenticationClient = new AuthenticationClient(
                NullLogger<AuthenticationClient>.Instance, tokens, null!, inMemorySettings,
                Requests, Connection,
                new ProfileClient(Requests, NullLogger<ProfileClient>.Instance, Connection),
                new LANCommander.SDK.Plugins.PluginEventBus(NullLogger<LANCommander.SDK.Plugins.PluginEventBus>.Instance));
            var authentication = new AuthenticationService(
                tokens, inMemorySettings, null!, Connection, authenticationClient,
                NullLogger<AuthenticationService>.Instance);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHttpClient();
            services.AddSingleton<IServerConfigurationRefresher, NoopRefresher>();
            services.AddLANCommanderClient<Launcher.Settings.Settings>();
            services.AddLANCommanderLauncher();
            _database.Open();
            services.RemoveAll<DbContextOptions<Launcher.Data.DatabaseContext>>();
            services.RemoveAll<DbContextOptions>();
            services.AddDbContext<Microsoft.EntityFrameworkCore.DbContext, Launcher.Data.DatabaseContext>(
                options => options.UseSqlite(_database));
            services.AddOptions<Launcher.Settings.Settings>().Configure(options =>
            {
                options.Authentication = settings.Authentication;
            });
            services.AddSingleton<INavigationService>(Navigation);
            services.AddSingleton<IBatteryService, NullBatteryService>();
            services.AddSingleton<IVolumeService, NullVolumeService>();
            services.AddSingleton<IDeviceCatalog, NullDeviceCatalog>();
            services.AddSingleton<INotificationService, FixtureNotificationService>();
            services.AddSingleton<ITaskbarProgressService, FixtureTaskbarProgressService>();
            services.AddSingleton<NotificationService>();
            services.AddSingleton<TaskbarProgressService>();
            services.AddSingleton<InstallService>();
            services.AddSingleton<IConnectionClient>(Connection);
            services.RemoveAll<LANCommander.Launcher.Services.Packaging.IPackagingSessionService>();
            services.AddSingleton<LANCommander.Launcher.Services.Packaging.IPackagingSessionService>(PackagingSession);
            services.AddSingleton<ISettingsProvider>(inMemorySettings);
            services.AddSingleton<ITokenProvider>(tokens);
            services.AddSingleton(Requests);
            services.AddSingleton(authentication);
            services.AddSingleton(authenticationClient);
            services.AddSingleton(_session);
            services.AddSingleton(new BeaconClient(
                NullLogger<BeaconClient>.Instance, new NoNetworkInterfaces()));
            _services = services.BuildServiceProvider();
            _services.GetRequiredService<Launcher.Data.DatabaseContext>().Database.EnsureCreated();
            var settingsProvider = _services.GetRequiredService<SettingsProvider<Launcher.Settings.Settings>>();
            ViewModel = new MainWindowViewModel(_services, Connection, authentication, settingsProvider);
        }

        /// <summary>
        /// The shell as after a normal online sign-in, with a session the server accepts. Imports started from it
        /// only reach the library download, which <see cref="RecoveryHandler.HoldLibrary"/> can hold.
        /// </summary>
        public async Task<ShellViewModel> SignedInShellAsync()
        {
            Connection.ServerOnline = false;
            await ViewModel.InitializeAsync();
            var shell = ViewModel.ShellViewModel;
            shell.SetOfflineMode(false);
            Connection.ComeBackOnline();
            _services.GetRequiredService<KeepAliveService>().StopWaiting(); // connecting ends the wait
            UseValidSession();
            return shell;
        }

        /// <summary>Replaces the expired stored session with one the server accepts, naming a user (and roles).</summary>
        public void UseValidSession(params string[] roles)
        {
            var claims = new List<System.Security.Claims.Claim>
            {
                new(System.Security.Claims.ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            };
            foreach (var role in roles)
                claims.Add(new(System.Security.Claims.ClaimTypes.Role, role));

            _services.GetRequiredService<ITokenProvider>().SetToken(new AuthToken
            {
                AccessToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                    claims: claims,
                    expires: DateTime.UtcNow.AddHours(1))),
                RefreshToken = "refresh-token",
                Expiration = DateTime.UtcNow.AddHours(1),
            });
        }

        public async ValueTask DisposeAsync()
        {
            ViewModel.LoginViewModel.Dispose();
            await _services.DisposeAsync();
            _session.Dispose();
            _httpClient.Dispose();
            await _database.DisposeAsync();
        }
    }

    /// <summary>The real navigation service, whose current view can be made to throw on demand.</summary>
    private sealed class FailingNavigation : INavigationService
    {
        private readonly NavigationService _inner = new();
        public bool FailCurrentView { get; set; }
        public int CurrentViewFailures;

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged
        {
            add => _inner.PropertyChanged += value;
            remove => _inner.PropertyChanged -= value;
        }

        public LANCommander.Launcher.ViewModels.ViewModelBase? CurrentView
        {
            get
            {
                if (!FailCurrentView) return _inner.CurrentView;
                Interlocked.Increment(ref CurrentViewFailures);
                throw new InvalidOperationException("Navigation unavailable");
            }
        }

        public bool IsNavigating => _inner.IsNavigating;
        public bool CanGoBack => _inner.CanGoBack;
        public bool FailNavigateTo { get; set; }
        public void NavigateTo(LANCommander.Launcher.ViewModels.ViewModelBase viewModel, bool clearHistory = false,
            Func<Task>? initializeAsync = null, bool replaceCurrent = false)
        {
            if (FailNavigateTo) throw new InvalidOperationException("Navigation unavailable");
            _inner.NavigateTo(viewModel, clearHistory, initializeAsync, replaceCurrent);
        }
        public bool IsInHistory(LANCommander.Launcher.ViewModels.ViewModelBase viewModel) => _inner.IsInHistory(viewModel);
        public void GoBack() => _inner.GoBack();
        public void ReplaceCurrent(LANCommander.Launcher.ViewModels.ViewModelBase viewModel) => _inner.ReplaceCurrent(viewModel);
    }

    /// <summary>The unsupported session, counting who listens to it.</summary>
    private sealed class CountingPackagingSession
        : LANCommander.Launcher.Services.Packaging.UnsupportedPackagingSessionService,
          LANCommander.Launcher.Services.Packaging.IPackagingSessionService
    {
        public int Listeners;

        /// <summary>Whether this machine could package games; unsupported unless a test says otherwise.</summary>
        public bool Supported { get; set; }
        bool LANCommander.Launcher.Services.Packaging.IPackagingSessionService.IsSupported => Supported;

        event EventHandler<LANCommander.Launcher.Services.Packaging.PackagingCounters>? LANCommander.Launcher.Services.Packaging.IPackagingSessionService.CountersChanged
        {
            add => Listeners++;
            remove => Listeners--;
        }

        event EventHandler<string>? LANCommander.Launcher.Services.Packaging.IPackagingSessionService.Logged
        {
            add => Listeners++;
            remove => Listeners--;
        }

        event EventHandler? LANCommander.Launcher.Services.Packaging.IPackagingSessionService.InstallerExited
        {
            add => Listeners++;
            remove => Listeners--;
        }

        event EventHandler<string>? LANCommander.Launcher.Services.Packaging.IPackagingSessionService.ElevationRequired
        {
            add => Listeners++;
            remove => Listeners--;
        }
    }

    private sealed class NoopRefresher : IServerConfigurationRefresher
    {
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class InMemorySettings(Launcher.Settings.Settings settings) : ISettingsProvider
    {
        public SDK.Models.Settings CurrentValue => settings;
        public void Update(Action<SDK.Models.Settings> patch) => patch(settings);
    }

    private sealed class RecoveryHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public int LibraryRequests;

        /// <summary>While set, library downloads wait for it, holding an import at its first step.</summary>
        public TaskCompletionSource? HoldLibrary { get; set; }

        /// <summary>What the server's settings say about user libraries.</summary>
        public bool UserLibrariesEnabled { get; set; } = true;

        /// <summary>How often the launcher asked whether a browser sign-in had finished.</summary>
        public int TokenRedemptions;

        /// <summary>The server answers, but fails while checking a session.</summary>
        public bool FailValidation { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<string> Paths { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Enqueue(request.RequestUri!.AbsolutePath);

            if (request.RequestUri!.AbsolutePath == "/api/Library")
            {
                Interlocked.Increment(ref LibraryRequests);
                if (HoldLibrary is { } hold)
                    await hold.Task;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            }

            return await Respond(request);
        }

        private Task<HttpResponseMessage> Respond(HttpRequestMessage request)
        {
            RequestCount++;
            // The browser sign-in hasn't finished yet
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/Auth/Token/"))
            {
                Interlocked.Increment(ref TokenRedemptions);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (FailValidation && request.RequestUri!.AbsolutePath == "/api/Auth/Validate")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            if (request.RequestUri!.AbsolutePath == "/api/Auth/Refresh")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

            var body = request.RequestUri.AbsolutePath == "/api/Auth/AuthenticationProviders"
                ? JsonSerializer.Serialize(new[] { new { Name = "External sign-in", Slug = "external" } })
                : JsonSerializer.Serialize(new
                {
                    Authentication = new
                    {
                        AutoRedirectToProvider = true,
                        AllowPassword = false,
                        AllowRegistration = false,
                    },
                    Library = new { EnableUserLibraries = UserLibrariesEnabled },
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body),
            });
        }
    }

    private sealed class NoNetworkInterfaces : INetworkInformationProvider
    {
        public string GetMacAddress() => string.Empty;
        public string GetComputerName() => string.Empty;
        public string GetIpAddress() => string.Empty;
        public IEnumerable<NetworkInterface> GetNetworkInterfaces() => [];
        public IEnumerable<IPAddress> GetBroadcastAddresses() => [];
    }

    private sealed class ConnectedClient : IConnectionClient
    {
        public event EventHandler? OnConnect;
        public event EventHandler? OnDisconnect;
        public event EventHandler? OnServerAddressChanged;
        public event EventHandler? OnOfflineModeEnabled;
        public event EventHandler? OnConnectionLost;
        public void LoseConnection()
        {
            Disconnected = true;
            OnConnectionLost?.Invoke(this, EventArgs.Empty);
        }
        public bool Disconnected { get; private set; }
        public void ComeBackOnline()
        {
            Disconnected = false;
            _offline = false;
        }
        public bool ServerOnline { get; set; } = true;
        public bool FailDiscovery { get; set; }
        public int DiscoveryAttempts { get; private set; }
        public int PingAttempts { get; private set; }
        private bool _offline;
        public bool IsConnected() => !Disconnected;
        public bool IsConfigured() => true;
        public bool IsOfflineMode() => _offline;
        public bool HasServerAddress() => true;
        public Uri GetServerAddress() => new("https://server.test");
        public Task UpdateServerAddressAsync(string address)
        {
            DiscoveryAttempts++;
            return FailDiscovery
                ? Task.FromException(new InvalidAddressException("Server unreachable"))
                : Task.CompletedTask;
        }
        public Task UpdateServerAddressAsync(Uri address) => UpdateServerAddressAsync(address.ToString());
        public Task<bool> ConnectAsync() => Task.FromResult(true);
        public Task<bool> DisconnectAsync()
        {
            Disconnected = true;
            return Task.FromResult(true);
        }
        public async Task EnableOfflineModeAsync()
        {
            await DisconnectAsync();
            _offline = true;
        }
        public Task<bool> PingAsync(Uri? serverAddress = null)
        {
            PingAttempts++;
            return Task.FromResult(ServerOnline);
        }
    }
}
