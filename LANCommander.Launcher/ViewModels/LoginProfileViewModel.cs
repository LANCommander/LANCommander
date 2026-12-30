using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using LANCommander.SDK.Models;

namespace LANCommander.Launcher.ViewModels;

public enum ProfileServerStatus
{
    Unknown,
    Online,
    Unreachable,
}

/// <summary>
/// One saved profile on the sign-in screen: one account on one server.
/// </summary>
public partial class LoginProfileViewModel : ViewModelBase
{
    // The design's avatar fills. A profile keeps its colour across launches because it's picked
    // from the account, not from the profile's place in the list.
    private static readonly Color[] AvatarColors =
    [
        Color.Parse("#177DDC"),
        Color.Parse("#642AB5"),
        Color.Parse("#08827F"),
        Color.Parse("#CB2B83"),
        Color.Parse("#D87A16"),
        Color.Parse("#49AA19"),
    ];

    public Guid Id { get; }
    public Guid UserId { get; }
    public Uri ServerAddress { get; }
    public string UserName { get; }
    public string DisplayName { get; }
    public string ServerName { get; }

    /// <summary>The providers the account last signed in with; empty for a password.</summary>
    public IReadOnlyList<string> SignInProviders { get; }

    /// <summary>The server as typed into an address bar, without the scheme.</summary>
    public string ServerHost { get; }

    public string Initials { get; }
    public IBrush AvatarBrush { get; }

    public bool IsLastUsed { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Note))]
    private bool _hasStoredSession;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Note), nameof(IsOnline), nameof(IsUnreachable), nameof(HasKnownStatus))]
    private ProfileServerStatus _serverStatus;

    [ObservableProperty]
    private bool _isSelected;

    public bool IsOnline => ServerStatus == ProfileServerStatus.Online;
    public bool IsUnreachable => ServerStatus == ProfileServerStatus.Unreachable;
    public bool HasKnownStatus => ServerStatus != ProfileServerStatus.Unknown;

    /// <summary>The note at the end of the row: why this profile might not sign in, else that it was last used.</summary>
    public string Note => IsUnreachable
        ? Localize(Strings.Authentication.Profiles.Unreachable)
        : IsLastUsed ? Localize(Strings.Authentication.Profiles.LastUsed) : string.Empty;

    public LoginProfileViewModel(AuthenticationProfile profile, bool isLastUsed)
    {
        Id = profile.Id;
        UserId = profile.UserId;
        ServerAddress = profile.ServerAddress;
        UserName = profile.UserName ?? string.Empty;
        DisplayName = profile.DisplayName ?? UserName;
        ServerHost = HostOf(profile.ServerAddress);
        ServerName = String.IsNullOrWhiteSpace(profile.ServerName) ? ServerHost : profile.ServerName;
        Initials = InitialsOf(DisplayName);
        AvatarBrush = new SolidColorBrush(ColorFor(profile.UserId == Guid.Empty ? profile.Id : profile.UserId));
        IsLastUsed = isLastUsed;
        SignInProviders = profile.SignInProviders?.ToList() ?? new();
        _hasStoredSession = !String.IsNullOrEmpty(profile.Token?.AccessToken);
    }

    public static string HostOf(Uri? address) => address?.Authority ?? string.Empty;

    public static string InitialsOf(string? name)
    {
        var words = (name ?? string.Empty)
            .Split([' ', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);

        var initials = words.Length switch
        {
            0 => "?",
            1 => words[0][..Math.Min(2, words[0].Length)],
            _ => string.Concat(words[0][0], words[^1][0]),
        };

        return initials.ToUpperInvariant();
    }

    public static Color ColorFor(Guid id)
    {
        // Not GetHashCode: it changes between runs, and the colour mustn't.
        var sum = id.ToByteArray().Aggregate(0, (total, b) => total + b);

        return AvatarColors[sum % AvatarColors.Length];
    }
}

/// <summary>
/// A server the add-profile form offers: one a profile already uses, or one found on the network.
/// </summary>
public partial class LoginServerOption : ViewModelBase
{
    public string Name { get; }
    public string Address { get; }
    public string DisplayAddress { get; }

    /// <summary>Whether the server has a name beyond its address, which then shows beside it.</summary>
    public bool HasName { get; }

    [ObservableProperty]
    private bool _isSelected;

    public LoginServerOption(string? name, Uri address)
    {
        Address = address.ToString();
        DisplayAddress = LoginProfileViewModel.HostOf(address);
        HasName = !String.IsNullOrWhiteSpace(name) && name != DisplayAddress;
        Name = HasName ? name! : DisplayAddress;
    }
}
