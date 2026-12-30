using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LANCommander.SDK.Models;
using LANCommander.SDK.Rpc.Client;
using LANCommander.SDK.Rpc.Server;

namespace LANCommander.SDK.Services;

// Base Client
public class RpcClient(IRpcSubscriber subscriber)
{
    internal static IRpcHub Hub { get; set; }
    
    IRpcSubscriber _subscriber = subscriber;

    public bool IsConnected => _subscriber.IsConnectedAsync().Result;

    public async Task<bool> ConnectAsync(Uri address)
        => await _subscriber.ConnectAsync(address);
    
    public async Task<bool> DisconnectAsync()
        => await _subscriber.DisconnectAsync();

    /// <summary>The hub dropped and SignalR's own reconnect gave up. Not raised by <see cref="DisconnectAsync"/>.</summary>
    public event EventHandler ConnectionLost
    {
        add
        {
            if (_subscriber is IRpcConnectionEvents events)
                events.ConnectionLost += value;
        }
        remove
        {
            if (_subscriber is IRpcConnectionEvents events)
                events.ConnectionLost -= value;
        }
    }
}