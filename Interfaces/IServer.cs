using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HRpc.Core;
using HRpc.Events;
using ErrorEventArgs = HRpc.Events.ErrorEventArgs;

namespace HRpc.Interfaces
{
    /// <summary>
    /// The server side of any transport. How to start differs per transport: see
    /// <see cref="ITcpServer"/>, <see cref="IPipeServer"/> and <see cref="Server"/>.
    /// </summary>
    public interface IServer : IDisposable
#if !NETFRAMEWORK
        , IAsyncDisposable
#endif
    {
        event EventHandler<ConnectionEventArgs>? ClientConnected;
        event EventHandler<ConnectionEventArgs>? ClientDisconnected;
        event EventHandler<MessageReceivedEventArgs>? MessageReceived;
        event EventHandler<ErrorEventArgs>? ErrorOccurred;

        /// <summary>Ids of the clients connected right now.</summary>
        IReadOnlyCollection<string> ConnectedClients { get; }

        /// <summary>Registers a handler that answers requests named <paramref name="eventName"/>.</summary>
        void OnRequest(string eventName, Func<IEventMessage, Task<object?>> handler);

        /// <summary>Registers a handler that also gets the client id and a cancellation token.</summary>
        void OnRequest(string eventName, Func<IEventMessage, RequestContext, Task<object?>> handler);

        /// <summary>Pushes an event to one client.</summary>
        Task SendAsync(string clientId, IEventMessage message, CancellationToken cancellationToken = default);

        /// <summary>Pushes an event to every connected client and returns how many it reached.</summary>
        Task<int> BroadcastAsync(IEventMessage message, CancellationToken cancellationToken = default);

        Task StopAsync();
    }
}
