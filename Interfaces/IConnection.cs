using System;
using System.Threading;
using System.Threading.Tasks;

namespace HRpc.Interfaces
{
    /// <summary>
    /// The client side of any transport. How to connect differs per transport: see
    /// <see cref="ITcpConnection"/>, <see cref="IPipeConnection"/> and <see cref="HRpc.Core.Connection"/>.
    /// </summary>
    public interface IConnection : IDisposable
#if !NETFRAMEWORK
        , IAsyncDisposable
#endif
    {
        event EventHandler<Events.MessageReceivedEventArgs>? MessageReceived;
        event EventHandler<Events.ConnectionEventArgs>? Connected;
        event EventHandler<Events.ConnectionEventArgs>? Disconnected;
        event EventHandler<Events.ErrorEventArgs>? ErrorOccurred;

        bool IsConnected { get; }

        /// <summary>Sends an event without waiting for a reply.</summary>
        Task SendAsync(IEventMessage message, CancellationToken cancellationToken = default);

        /// <summary>
        /// Sends a request and waits for its response. See
        /// <see cref="HRpc.Core.TcpConnection.SendAndWaitAsync"/> for the exceptions it throws.
        /// </summary>
        Task<IEventMessage> SendAndWaitAsync(IEventMessage message, TimeSpan timeout, CancellationToken cancellationToken = default);

        Task CloseAsync();
    }
}
