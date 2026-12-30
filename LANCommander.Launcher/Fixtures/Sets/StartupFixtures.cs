#if DEBUG
using System;
using System.Collections.Generic;
using LANCommander.Launcher.ViewModels;
using LANCommander.SDK.Models;

namespace LANCommander.Launcher.Fixtures.Sets;

/// <summary>What the launcher shows before the shell: splash and signing in.</summary>
public static class StartupFixtures
{
    public static IReadOnlyList<ViewFixture> All { get; } =
    [
        new("Startup.Splash", "Splash screen while connecting", context =>
        {
            var splash = context.Main.SplashViewModel;
            splash.UpdateStatus("Connecting to server...");

            return context.MainWindow(splash);
        }),

        new("Startup.Splash.BigScreen", "Splash screen in big screen mode, laid out for a TV", context =>
        {
            var splash = context.Main.SplashViewModel;
            splash.UpdateStatus("Connecting to server...");
            splash.IsBigScreen = true;

            return context.MainWindow(splash);
        })
        {
            Width = 1920,
            Height = 1080,
        },

        // First launch: nobody has signed in, so there are no profiles and the form adds one
        Login("Startup.Login", "Adding the first profile: which server, and who", _ => { }),

        Login("Startup.Login.Filled", "Adding the first profile, with the username entered", login =>
        {
            login.Username = "pat";
        }),

        Login("Startup.Login.Error", "The server couldn't be asked how the account signs in", login =>
        {
            login.Username = "pat";
            login.HasError = true;
            login.StatusMessage = "Connection failed: The server didn't answer.";
        }),

        Login("Startup.Login.Register", "Creating an account while adding a profile", login =>
        {
            login.IsRegistering = true;
            login.Username = "newplayer";
            login.PasswordRequirements = "At least 8 characters, with a number and a symbol.";
        }),

        Login("Startup.Login.StepPassword", "Past the username: the account signs in with a password", login =>
        {
            login.Username = "sam";
            login.IsChoosingMethod = true;
        }),

        Login("Startup.Login.StepLinked", "Past the username: the account is linked to Discord", login =>
        {
            login.AuthenticationProviders.Add(Discord);
            login.Username = "sam";
            login.MethodProviders.Add(Discord);
            login.IsChoosingMethod = true;
        }),

        Login("Startup.Login.ProvidersOnly", "A server without passwords: no username, only its provider", login =>
        {
            login.AllowPassword = false;
            login.AuthenticationProviders.Add(new AuthenticationProvider { Name = "Authentik", Slug = "authentik" });
        }),

        Login("Startup.Login.Discovered", "Adding the first profile, choosing from servers found on the network", login =>
        {
            login.Servers.Clear();
            login.Servers.Add(new LoginServerOption("Basement LAN", FixtureProfiles.Basement));
            login.Servers.Add(new LoginServerOption("LAN Party 2026", new Uri("http://192.168.1.50:1337/")));
            login.Servers.Add(new LoginServerOption("Den", FixtureProfiles.Den));
            ChooseServer(login, login.Servers[0]);
        }),

        Login("Startup.Login.OtherAddress", "Adding a profile on a server typed in, which couldn't be reached", login =>
        {
            ChooseServer(login, null);
            login.OtherServerAddress = "192.168.1.99:1337";
            login.Username = "pat";
            login.HasError = true;
            login.StatusMessage = "Connection failed: No LANCommander server responded at 192.168.1.99:1337.";
        }),

        // Profiles saved on this device
        Profiles("Startup.Profiles", "Choosing a saved profile: only its password is left to type", _ => { }),

        Profiles("Startup.Profiles.AddProfile", "Adding a profile beside the saved ones", login =>
        {
            login.Servers.Add(new LoginServerOption("Den", FixtureProfiles.Den));
            login.ShowAddProfile();
        }),

        Profiles("Startup.Profiles.SignedIn", "A saved profile that stayed signed in, which goes straight back in", _ => { },
            FixtureProfiles.AlexOnHq),

        Profiles("Startup.Profiles.Unreachable", "A saved profile whose server can't be reached, playing offline instead",
            login => login.ShowProfile(login.Profiles[3]),
            FixtureProfiles.AlexOnWinterLan),

        Profiles("Startup.Profiles.UnreachableSignedOut", "A signed-out profile whose server can't be reached still plays offline",
            login => login.ShowProfile(login.Profiles[3])),

        Profiles("Startup.Profiles.Error", "A password the server turned down, under its field", login =>
        {
            login.HasError = true;
            login.StatusMessage = "HQ didn't accept that password. Try again.";
        }),

        Profiles("Startup.Profiles.Linked", "A saved profile that signs in with Discord, or a password instead", login =>
        {
            login.AuthenticationProviders.Add(Discord);
            login.ShowProfile(login.Profiles[1]);
        }),

        Profiles("Startup.Profiles.Waiting", "Waiting on Discord's sign-in page in the browser", login =>
        {
            login.AuthenticationProviders.Add(Discord);
            login.ShowProfile(login.Profiles[1]);
            login.WaitingProvider = Discord;
            login.IsWaitingForBrowser = true;
        }),
    ];

    private static readonly AuthenticationProvider Discord = new() { Name = "Discord", Slug = "discord" };

    /// <summary>Chooses a server in the add-profile list without connecting to it.</summary>
    private static void ChooseServer(LoginViewModel login, LoginServerOption? server)
    {
        foreach (var option in login.Servers)
            option.IsSelected = option == server;

        login.SelectedServer = server;
        login.IsOtherServerSelected = server == null;
        login.ServerAddress = server?.Address ?? login.OtherServerAddress;
    }

    private static ViewFixture Login(string name, string description, Action<LoginViewModel> configure) =>
        new(name, description, context =>
        {
            var login = context.Main.LoginViewModel;

            login.LoadProfiles();
            configure(login);

            return context.MainWindow(login);
        });

    /// <summary>
    /// The sign-in screen with the design's four profiles saved. Winter LAN's server doesn't answer;
    /// the others do.
    /// </summary>
    private static ViewFixture Profiles(string name, string description, Action<LoginViewModel> configure, params Guid[] signedIn) =>
        new(name, description, context =>
        {
            FixtureProfiles.Seed(context, signedIn);

            var login = context.Main.LoginViewModel;

            login.LoadProfiles();

            foreach (var profile in login.Profiles)
                profile.ServerStatus = profile.Id == FixtureProfiles.AlexOnWinterLan
                    ? ProfileServerStatus.Unreachable
                    : ProfileServerStatus.Online;

            login.InstalledGameCount = 12;

            configure(login);

            return context.MainWindow(login);
        });
}
#endif
