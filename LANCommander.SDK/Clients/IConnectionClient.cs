using System;
using System.Threading.Tasks;

namespace LANCommander.SDK.Services;

public interface IConnectionClient
{
    public event EventHandler OnConnect;
    public event EventHandler OnDisconnect;
    public event EventHandler OnServerAddressChanged;
    public event EventHandler OnOfflineModeEnabled;

    /// <summary>
    /// The server connection dropped and could not be re-established on its own. Not raised when the connection
    /// is closed on purpose (logout, going offline, switching servers). Raised off the UI thread.
    /// </summary>
    public event EventHandler OnConnectionLost;
    
    public bool IsConnected();
    public bool IsConfigured();
    public bool IsOfflineMode();
    public bool HasServerAddress();
    public Uri GetServerAddress();

    /// <summary>
    /// The version the server reported (its <c>X-API-Version</c> header) when this client last connected,
    /// or null before then or when it reported none.
    /// </summary>
    public string ServerVersion => null;
    
    /// <summary>
    /// Set the server address to use for all API requests. Address is validated and checked for validity.
    /// It doesn't open the hub; call <see cref="ConnectAsync"/> once signed in.
    /// </summary>
    /// <param name="address">The address to resolve for a LANCommander server</param>
    public Task UpdateServerAddressAsync(string address);
    public Task UpdateServerAddressAsync(Uri address);

    public Task<bool> ConnectAsync();
    public Task<bool> DisconnectAsync();
    public Task EnableOfflineModeAsync();
    public Task<bool> PingAsync(Uri serverAddress = null);
}