using System.Collections.Concurrent;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;
using Microsoft.Extensions.Logging;

namespace LANCommander.Launcher.Services;

/// <summary>
/// Who on the server is playing what right now, kept current from what the server pushes. The
/// views read it and redraw on <see cref="Changed"/>.
/// </summary>
public sealed class PresenceService : IDisposable
{
    private readonly PresenceClient _client;
    private readonly ILogger<PresenceService> _logger;
    private readonly ConcurrentDictionary<Guid, UserPresence> _byUser = new();
    private readonly Func<Task<IReadOnlyList<UserPresence>>> _getAll;
    private readonly Func<Task<PresenceVisibility?>> _getVisibility;

    /// <summary>Guards the refresh bookkeeping below and the pushes that feed it, so neither is lost to the other.</summary>
    private readonly object _gate = new();
    private int _refreshGeneration;

    /// <summary>
    /// While a refresh is fetching: what was pushed since it started (null for ended), and whether this user changed
    /// their visibility. The fetched snapshot may predate these, so they are laid over it rather than wiped by it.
    /// </summary>
    private Dictionary<Guid, UserPresence?>? _pushedDuringRefresh;
    private bool _visibilitySetDuringRefresh;

    public PresenceService(PresenceClient client, ILogger<PresenceService> logger)
        : this(client, logger, client.GetAsync, client.GetVisibilityAsync)
    {
    }

    /// <summary>Lets tests hold a refresh's fetch open; the client's own calls go through the shared hub.</summary>
    internal PresenceService(
        PresenceClient client,
        ILogger<PresenceService> logger,
        Func<Task<IReadOnlyList<UserPresence>>> getAll,
        Func<Task<PresenceVisibility?>> getVisibility)
    {
        _client = client;
        _logger = logger;
        _getAll = getAll;
        _getVisibility = getVisibility;

        _client.PresenceChanged += OnPresenceChanged;
        _client.PresenceEnded += OnPresenceEnded;
        _client.Connected += OnConnected;
        _client.Disconnected += OnDisconnected;
    }

    /// <summary>
    /// Raised off the UI thread when presence changes: with the user whose presence changed, or
    /// null when everything may have.
    /// </summary>
    public event EventHandler<Guid?>? Changed;

    /// <summary>Raised off the UI thread when this user's own visibility is known or changes.</summary>
    public event EventHandler? VisibilityChanged;

    /// <summary>This user's visibility, or null until the server says.</summary>
    public PresenceVisibility? Visibility { get; private set; }

    /// <summary>What the user is playing, or null when they aren't playing or hide it.</summary>
    public UserPresence? Get(Guid userId) => _byUser.TryGetValue(userId, out var presence) ? presence : null;

    /// <summary>Everyone playing the game, by name.</summary>
    public IReadOnlyList<UserPresence> ForGame(Guid gameId) => _byUser.Values
        .Where(p => p.GameId == gameId)
        .OrderBy(p => p.UserName, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    /// <summary>Fetches everyone's presence and this user's visibility again.</summary>
    public async Task RefreshAsync()
    {
        int generation;

        lock (_gate)
        {
            generation = ++_refreshGeneration;
            _pushedDuringRefresh = new();
            _visibilitySetDuringRefresh = false;
        }

        IReadOnlyList<UserPresence> all;
        PresenceVisibility? visibility;

        try
        {
            all = await _getAll();
            visibility = await _getVisibility();
        }
        catch
        {
            lock (_gate)
                if (generation == _refreshGeneration)
                    _pushedDuringRefresh = null;

            throw;
        }

        bool applyVisibility;

        lock (_gate)
        {
            if (generation != _refreshGeneration)
                return;

            _byUser.Clear();

            foreach (var presence in all)
                _byUser[presence.UserId] = presence;

            foreach (var (userId, pushed) in _pushedDuringRefresh!)
            {
                if (pushed == null)
                    _byUser.TryRemove(userId, out _);
                else
                    _byUser[userId] = pushed;
            }

            applyVisibility = !_visibilitySetDuringRefresh;
            _pushedDuringRefresh = null;
        }

        if (applyVisibility)
            SetVisibility(visibility);

        Changed?.Invoke(this, null);
    }

    /// <summary>Sets this user's visibility. False when the server didn't take it.</summary>
    public async Task<bool> SetVisibilityAsync(PresenceVisibility visibility)
    {
        if (!await _client.SetVisibilityAsync(visibility))
            return false;

        lock (_gate)
            if (_pushedDuringRefresh != null)
                _visibilitySetDuringRefresh = true;

        SetVisibility(visibility);

        return true;
    }

    private void SetVisibility(PresenceVisibility? visibility)
    {
        if (Visibility == visibility)
            return;

        Visibility = visibility;
        VisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPresenceChanged(object? sender, UserPresence presence)
    {
        lock (_gate)
        {
            _byUser[presence.UserId] = presence;
            if (_pushedDuringRefresh != null)
                _pushedDuringRefresh[presence.UserId] = presence;
        }

        Changed?.Invoke(this, presence.UserId);
    }

    private void OnPresenceEnded(object? sender, Guid userId)
    {
        bool removed;

        lock (_gate)
        {
            removed = _byUser.TryRemove(userId, out _);

            if (_pushedDuringRefresh != null)
                _pushedDuringRefresh[userId] = null;
        }

        if (removed)
            Changed?.Invoke(this, userId);
    }

    private void OnConnected(object? sender, EventArgs e)
    {
        _ = RefreshSafelyAsync();
    }

    private void OnDisconnected(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            _refreshGeneration++;
            _pushedDuringRefresh = null;

            _byUser.Clear();
        }

        Changed?.Invoke(this, null);

        SetVisibility(null);
    }

    private async Task RefreshSafelyAsync()
    {
        try
        {
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not refresh presence");
        }
    }

    public void Dispose()
    {
        _client.PresenceChanged -= OnPresenceChanged;
        _client.PresenceEnded -= OnPresenceEnded;
        _client.Connected -= OnConnected;
        _client.Disconnected -= OnDisconnected;
    }
}
