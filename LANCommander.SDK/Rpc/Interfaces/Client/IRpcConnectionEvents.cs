using System;

namespace LANCommander.SDK.Rpc.Client;

/// <summary>
/// Connection lifetime events of an <see cref="IRpcSubscriber"/>. Kept off <see cref="IRpcSubscriber"/> itself,
/// which the SignalR source generator turns into hub client registrations.
/// </summary>
internal interface IRpcConnectionEvents
{
    /// <summary>
    /// The hub closed without anyone asking it to, after its automatic reconnect attempts gave up.
    /// Not raised when the connection is closed on purpose through DisconnectAsync.
    /// </summary>
    event EventHandler ConnectionLost;
}
