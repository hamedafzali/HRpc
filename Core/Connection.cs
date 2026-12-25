using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using HRpc.Core;
using HRpc.Events;
using HRpc.Interfaces;
using HRpc.Models;
using HRpc.Utils;
using ErrorEventArgs = HRpc.Events.ErrorEventArgs;

namespace HRpc.Core
{
    public class Connection : IConnection
    {
        private TcpConnection? _tcpConnection;
        private PipeConnection? _pipeConnection;
        private TransportType _transportType;

        public TransportType TransportType
        {
            get => _transportType;
            set
            {
                if (_transportType != value)
                {
                    DisposeCurrentConnection();
                    _transportType = value;
                }
            }
        }

        public event EventHandler<MessageReceivedEventArgs>? MessageReceived;
        public event EventHandler<ConnectionEventArgs>? Connected;
        public event EventHandler<ConnectionEventArgs>? Disconnected;
        public event EventHandler<ErrorEventArgs>? ErrorOccurred;

        public bool IsConnected => (_tcpConnection?.IsConnected ?? false) || (_pipeConnection?.IsConnected ?? false);

        /// <summary>
        /// Maximum size, in UTF-8 encoded bytes, of a single incoming message. Propagated to the
        /// underlying transport connection when <see cref="ConnectAsync"/> is called.
        /// </summary>
        public int MaxMessageSizeBytes { get; set; } = MessageSizeLimits.DefaultMaxMessageSizeBytes;

        private TimeSpan? _keepAlive;

        /// <summary>
        /// TCP only: keepalive idle time. See <see cref="TcpConnection.KeepAlive"/>. Propagated
        /// when <see cref="ConnectAsync"/> is called.
        /// </summary>
        public TimeSpan? KeepAlive
        {
            get => _keepAlive;
            set
            {
                SocketKeepAlive.Validate(value);
                _keepAlive = value;
            }
        }

        /// <summary>
        /// Pipes only: connect only to a server running as the current user; on by default. See
        /// <see cref="PipeConnection.CurrentUserOnly"/>. Propagated when <see cref="ConnectAsync"/>
        /// is called.
        /// </summary>
        public bool CurrentUserOnly { get; set; } = true;

        /// <summary>
        /// Connects to <paramref name="target"/>: "host:port" for TCP, with an IPv6 address in
        /// brackets as in "[::1]:9000", or a pipe name for pipes.
        /// </summary>
        public async Task ConnectAsync(string target, CancellationToken cancellationToken = default)
        {
            DisposeCurrentConnection();

            if (TransportType == TransportType.Tcp)
            {
                var (host, port) = ParseTcpTarget(target);

                _tcpConnection = new TcpConnection { MaxMessageSizeBytes = MaxMessageSizeBytes, KeepAlive = KeepAlive };
                _tcpConnection.MessageReceived += OnMessageReceived;
                _tcpConnection.Connected += OnConnected;
                _tcpConnection.Disconnected += OnDisconnected;
                _tcpConnection.ErrorOccurred += OnErrorOccurred;

                await _tcpConnection.ConnectAsync(host, port, cancellationToken);
            }
            else if (TransportType == TransportType.Pipe)
            {
                _pipeConnection = new PipeConnection { MaxMessageSizeBytes = MaxMessageSizeBytes, CurrentUserOnly = CurrentUserOnly };
                _pipeConnection.MessageReceived += OnMessageReceived;
                _pipeConnection.Connected += OnConnected;
                _pipeConnection.Disconnected += OnDisconnected;
                _pipeConnection.ErrorOccurred += OnErrorOccurred;

                await _pipeConnection.ConnectAsync(target, cancellationToken);
            }
            else
            {
                throw new InvalidOperationException("Unsupported TransportType");
            }
        }

        private static (string Host, int Port) ParseTcpTarget(string target)
        {
            var separator = target.LastIndexOf(':');
            if (separator > 0 && int.TryParse(target.Substring(separator + 1), out var port))
            {
                var host = target.Substring(0, separator);
                if (host[0] == '[')
                {
                    var closed = host[host.Length - 1] == ']';
                    host = host.Trim('[', ']');
                    if (closed && host.Length == separator - 2 && IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        return (host, port);
                    }
                }
                else if (host.IndexOf(':') < 0)
                {
                    return (host, port);
                }
            }

            throw new ArgumentException("For TCP, target must be 'host:port' or '[IPv6 address]:port'", nameof(target));
        }

        /// <summary>
        /// Sends an event without waiting for a reply. Cancelling stops the wait; the message is
        /// still delivered if writing it had already started.
        /// </summary>
        public async Task SendAsync(IEventMessage message, CancellationToken cancellationToken = default)
        {
            if (_tcpConnection != null)
            {
                await _tcpConnection.SendAsync(message, cancellationToken);
            }
            else if (_pipeConnection != null)
            {
                await _pipeConnection.SendAsync(message, cancellationToken);
            }
            else
            {
                throw new InvalidOperationException("Not connected");
            }
        }

        /// <summary>
        /// Sends <paramref name="message"/> as a request and asynchronously waits for the peer's
        /// matching response, correlated by a freshly generated "cid". See
        /// <see cref="TcpConnection.SendAndWaitAsync"/> for the full contract (timeout/error
        /// behavior), which this delegates to.
        /// </summary>
        public Task<IEventMessage> SendAndWaitAsync(IEventMessage message, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (_tcpConnection != null)
            {
                return _tcpConnection.SendAndWaitAsync(message, timeout, cancellationToken);
            }
            else if (_pipeConnection != null)
            {
                return _pipeConnection.SendAndWaitAsync(message, timeout, cancellationToken);
            }
            else
            {
                throw new InvalidOperationException("Not connected");
            }
        }

        public async Task CloseAsync()
        {
            if (_tcpConnection != null)
            {
                await _tcpConnection.CloseAsync();
            }
            else if (_pipeConnection != null)
            {
                await _pipeConnection.CloseAsync();
            }
        }

        public void Dispose()
        {
            DisposeCurrentConnection();
        }

#if !NETFRAMEWORK
        /// <summary>
        /// Closes the connection, like <see cref="CloseAsync"/>, then disposes it. Don't call this
        /// from inside a <see cref="MessageReceived"/> handler, which it would wait for.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            // The transport closes with this still subscribed, so Disconnected is raised.
            if (_tcpConnection != null)
            {
                await _tcpConnection.DisposeAsync().ConfigureAwait(false);
            }
            else if (_pipeConnection != null)
            {
                await _pipeConnection.DisposeAsync().ConfigureAwait(false);
            }

            Dispose();
            GC.SuppressFinalize(this);
        }
#endif

        private void DisposeCurrentConnection()
        {
            if (_tcpConnection != null)
            {
                _tcpConnection.MessageReceived -= OnMessageReceived;
                _tcpConnection.Connected -= OnConnected;
                _tcpConnection.Disconnected -= OnDisconnected;
                _tcpConnection.ErrorOccurred -= OnErrorOccurred;
                _tcpConnection.Dispose();
                _tcpConnection = null;
            }

            if (_pipeConnection != null)
            {
                _pipeConnection.MessageReceived -= OnMessageReceived;
                _pipeConnection.Connected -= OnConnected;
                _pipeConnection.Disconnected -= OnDisconnected;
                _pipeConnection.ErrorOccurred -= OnErrorOccurred;
                _pipeConnection.Dispose();
                _pipeConnection = null;
            }
        }

        private void OnMessageReceived(object? sender, MessageReceivedEventArgs e)
        {
            MessageReceived?.Invoke(this, e);
        }

        private void OnConnected(object? sender, ConnectionEventArgs e)
        {
            Connected?.Invoke(this, e);
        }

        private void OnDisconnected(object? sender, ConnectionEventArgs e)
        {
            Disconnected?.Invoke(this, e);
        }

        private void OnErrorOccurred(object? sender, ErrorEventArgs e)
        {
            ErrorOccurred?.Invoke(this, e);
        }
    }
}
