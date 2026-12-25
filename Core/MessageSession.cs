using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HRpc.Interfaces;
using HRpc.Models;
using HRpc.Utils;

namespace HRpc.Core
{
    /// <summary>
    /// The wire protocol for one open stream, shared by every transport: newline framing, the
    /// write lock, request/response correlation, the 1.4 capability handshake, cancellation and
    /// request dispatch. Transports only open the stream and own its lifetime.
    ///
    /// A client-role session dispatches everything inline on the read loop, exactly like 1.3. A
    /// server-role session reads into a bounded queue that a single processor drains in order, so
    /// "cancel" envelopes can be seen while a handler runs. With MaxConcurrentRequests = 1 the
    /// processor awaits each handler before touching the next message, which is 1.3's sequential
    /// semantics.
    /// </summary>
    internal sealed class MessageSession
    {
        private const int AbandonedCidCapacity = 1024;
        private const int ServerQueueCapacity = 64;

        private static readonly string[] LocalCaps = { MessageEnvelope.CapabilityCancel };

        private readonly Stream _stream;
        private readonly int _maxMessageSizeBytes;
        private readonly Action<MessageEnvelope> _onMessage;
        private readonly Action<string, Exception?> _onError;
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);

        // Client role.
        private readonly ConcurrentDictionary<string, TaskCompletionSource<MessageEnvelope>> _pendingRequests =
            new ConcurrentDictionary<string, TaskCompletionSource<MessageEnvelope>>();
        private readonly HashSet<string> _abandonedCids = new HashSet<string>();
        private readonly Queue<string> _abandonedOrder = new Queue<string>();
        private int _capsSent;
        private volatile bool _peerSupportsCancel;

        // Server role.
        private readonly Func<string, Func<IEventMessage, RequestContext, Task<object?>>?>? _resolveHandler;
        private readonly int _maxConcurrentRequests;
        private readonly ConcurrentDictionary<string, RequestState> _inflight = new ConcurrentDictionary<string, RequestState>();
        private readonly Func<bool>? _hasMessageSubscribers;
        private readonly TimeSpan? _sendTimeout;
        private readonly CancellationTokenSource _abortCts = new CancellationTokenSource();
        private int _aborted;
        private int _helloSent;

        private MessageSession(
            Stream stream,
            int maxMessageSizeBytes,
            string? clientId,
            Action<MessageEnvelope> onMessage,
            Action<string, Exception?> onError,
            Func<string, Func<IEventMessage, RequestContext, Task<object?>>?>? resolveHandler,
            Func<bool>? hasMessageSubscribers,
            int maxConcurrentRequests,
            TimeSpan? sendTimeout)
        {
            _stream = stream;
            _maxMessageSizeBytes = maxMessageSizeBytes;
            ClientId = clientId;
            _onMessage = onMessage;
            _onError = onError;
            _resolveHandler = resolveHandler;
            _hasMessageSubscribers = hasMessageSubscribers;
            _sendTimeout = sendTimeout;
            _maxConcurrentRequests = maxConcurrentRequests;
        }

        public static MessageSession ForClient(Stream stream, int maxMessageSizeBytes,
            Action<MessageEnvelope> onMessage, Action<string, Exception?> onError)
        {
            return new MessageSession(stream, maxMessageSizeBytes, null, onMessage, onError, null, null, 1, null);
        }

        public static MessageSession ForServer(Stream stream, int maxMessageSizeBytes, string clientId,
            Action<MessageEnvelope> onMessage, Action<string, Exception?> onError,
            Func<string, Func<IEventMessage, RequestContext, Task<object?>>?> resolveHandler, Func<bool> hasMessageSubscribers,
            int maxConcurrentRequests, TimeSpan? sendTimeout)
        {
            return new MessageSession(stream, maxMessageSizeBytes, clientId, onMessage, onError, resolveHandler,
                hasMessageSubscribers, maxConcurrentRequests, sendTimeout);
        }

        public string? ClientId { get; }

        /// <summary>True once a send timed out and the stream was closed because of it.</summary>
        public bool IsAborted => Volatile.Read(ref _aborted) != 0;

        private bool IsServer => _resolveHandler != null;

        /// <summary>
        /// Sends for a caller that may give up. Cancelling abandons a message still waiting for
        /// its turn. One already being written is left to finish in the background, because
        /// stopping it part-way would corrupt the framing for every later message.
        /// </summary>
        public async Task SendAsync(MessageEnvelope envelope, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sending = WriteAsync(envelope, cancellationToken, CancellationToken.None);
            if (cancellationToken.CanBeCanceled && !sending.IsCompleted)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = cancellationToken.Register(() => cancelled.TrySetResult(true));
                if (await Task.WhenAny(sending, cancelled.Task).ConfigureAwait(false) != sending)
                {
                    ObserveFault(sending);
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            await sending.ConfigureAwait(false);
        }

        // Serializes writes: concurrent WriteAsync calls on one stream can interleave partial
        // writes and corrupt the newline framing.
        public Task WriteAsync(MessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            return WriteAsync(envelope, cancellationToken, cancellationToken);
        }

        // queueToken abandons a message still waiting for its turn, which is always safe.
        // writeToken can stop one part-way, which corrupts the framing: only for a stream that is
        // about to be closed.
        private async Task WriteAsync(MessageEnvelope envelope, CancellationToken queueToken, CancellationToken writeToken)
        {
            var bytes = Encoding.UTF8.GetBytes(envelope.Serialize() + "\n");

            await _writeLock.WaitAsync(queueToken).ConfigureAwait(false);
            var timedOut = false;
            try
            {
                if (IsAborted)
                {
                    throw new IOException("The connection was closed because a send timed out.");
                }

                var writing = _stream.WriteAsync(bytes, 0, bytes.Length, writeToken);
                if (_sendTimeout.HasValue && !writing.IsCompleted)
                {
                    using var delayCts = new CancellationTokenSource();
                    await Task.WhenAny(writing, Task.Delay(_sendTimeout.Value, delayCts.Token)).ConfigureAwait(false);
                    delayCts.Cancel();
                    timedOut = !writing.IsCompleted;
                }

                if (timedOut)
                {
                    // Before the lock is released, so no queued message is written after a partial one.
                    Volatile.Write(ref _aborted, 1);
                    ObserveFault(writing);
                }
                else
                {
                    await writing.ConfigureAwait(false);
                }
            }
            finally
            {
                _writeLock.Release();
            }

            if (timedOut)
            {
                throw Abort();
            }
        }

        // The timed-out line may be partly written, so the stream can't be used again: closing it
        // ends the read loop and disconnects the client. Not under the write lock, because this
        // runs user code (ErrorOccurred and cancellation callbacks).
        private TimeoutException Abort()
        {
            var error = new TimeoutException(
                $"Client '{ClientId}' did not read a message within the send timeout of {_sendTimeout} and was disconnected.");
            try
            {
                _abortCts.Cancel();
            }
            catch (AggregateException)
            {
                // A handler's own cancellation callback threw.
            }

            try
            {
                _stream.Dispose();
            }
            catch (Exception)
            {
                // Already closing.
            }

            _onError(error.Message, error);
            return error;
        }

        private static void ObserveFault(Task task)
        {
            _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Reads until end of stream, a fatal error or cancellation. Reports its own errors and
        /// only returns normally (or with OperationCanceledException).
        /// </summary>
        public Task RunAsync(CancellationToken cancellationToken, string fatalErrorMessage)
        {
            return IsServer
                ? RunServerAsync(cancellationToken, fatalErrorMessage)
                : RunClientAsync(cancellationToken);
        }

        // ---- client role ----------------------------------------------------------------

        private async Task RunClientAsync(CancellationToken cancellationToken)
        {
            var reader = new BoundedLineReader(_stream, _maxMessageSizeBytes);

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line == null)
                    {
                        break;
                    }

                    MessageEnvelope msg;
                    try
                    {
                        msg = MessageEnvelope.Deserialize(line);
                    }
                    catch (Exception ex) when (ReceiveLoopErrors.IsRecoverableParseFailure(ex))
                    {
                        // Recoverable: the line boundary is intact, so resynchronization is free.
                        // Anything not a genuine parse failure falls through to the outer catch.
                        _onError(ex.Message, ex);
                        continue;
                    }

                    if (msg.Type == MessageEnvelope.MessageTypeHello)
                    {
                        _peerSupportsCancel = msg.Caps != null
                            && Array.IndexOf(msg.Caps, MessageEnvelope.CapabilityCancel) >= 0;
                        continue;
                    }

                    if ((msg.Type == MessageEnvelope.MessageTypeResponse || msg.Type == MessageEnvelope.MessageTypeErrorResponse)
                        && msg.Cid != null)
                    {
                        if (_pendingRequests.TryRemove(msg.Cid, out var pendingTcs))
                        {
                            // Routed to its SendAndWaitAsync caller instead of MessageReceived.
                            pendingTcs.TrySetResult(msg);
                            continue;
                        }

                        if (ForgetAbandoned(msg.Cid))
                        {
                            // A late reply to a request that already timed out or was cancelled.
                            continue;
                        }
                    }

                    _onMessage(msg);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when closing the connection.
            }
            catch (Exception ex)
            {
                _onError(ex.Message, ex);
            }
        }

        public async Task<IEventMessage> SendAndWaitAsync(IEventMessage message, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var cid = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<MessageEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingRequests[cid] = tcs;

            try
            {
                var envelope = new MessageEnvelope(message.EventName, message.PayloadValue)
                {
                    Cid = cid,
                    Type = MessageEnvelope.MessageTypeRequest,
                    // Advertised on requests only, so event-only traffic stays byte-identical to
                    // 1.3. Repeated until one write succeeds; the server answers hello once.
                    Caps = Volatile.Read(ref _capsSent) == 0 ? LocalCaps : null,
                };

                // Started before sending: a peer that has stopped reading blocks the write.
                using var timeoutCts = new CancellationTokenSource(timeout);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
                using var registration = linkedCts.Token.Register(() => tcs.TrySetCanceled(linkedCts.Token));

                var sending = SendRequestAsync(envelope, linkedCts.Token);
                await Task.WhenAny(sending, tcs.Task).ConfigureAwait(false);
                if (sending.IsFaulted)
                {
                    await sending.ConfigureAwait(false);
                }

                // Either sent, abandoned before its turn to be written, or still being written.
                // In the last case the write is left to finish in the background, because
                // stopping it part-way would corrupt the framing for every later message.
                ObserveFault(sending);

                MessageEnvelope response;
                try
                {
                    response = await tcs.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (!sending.IsCanceled)
                    {
                        Abandon(cid, message.EventName);
                    }

                    if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException($"No response for request '{message.EventName}' (cid {cid}) within {timeout}.");
                    }

                    throw;
                }

                if (response.Type == MessageEnvelope.MessageTypeErrorResponse)
                {
                    throw new RequestFailedException(response.Error?.Code, response.Error?.Message ?? "Request failed.");
                }

                return new EventMessage(response.EventName, response.PayloadValue);
            }
            finally
            {
                _pendingRequests.TryRemove(cid, out _);
            }
        }

        private async Task SendRequestAsync(MessageEnvelope envelope, CancellationToken queueToken)
        {
            await WriteAsync(envelope, queueToken, CancellationToken.None).ConfigureAwait(false);
            Volatile.Write(ref _capsSent, 1);
        }

        /// <summary>
        /// Fails every still-pending <see cref="SendAndWaitAsync"/> call rather than leaving it
        /// awaiting a response that can never arrive.
        /// </summary>
        public void FailPendingRequests()
        {
            foreach (var cid in _pendingRequests.Keys)
            {
                if (_pendingRequests.TryRemove(cid, out var tcs))
                {
                    tcs.TrySetException(new InvalidOperationException("Connection closed while awaiting a response."));
                }
            }
        }

        // Remembers a timed-out or cancelled cid so its late reply is dropped instead of surfacing
        // as MessageReceived, and tells a cancel-capable server to stop working on it.
        private void Abandon(string cid, string eventName)
        {
            lock (_abandonedCids)
            {
                if (_abandonedCids.Add(cid))
                {
                    _abandonedOrder.Enqueue(cid);
                    if (_abandonedOrder.Count > AbandonedCidCapacity)
                    {
                        _abandonedCids.Remove(_abandonedOrder.Dequeue());
                    }
                }
            }

            if (_peerSupportsCancel)
            {
                _ = SendCancelAsync(cid, eventName);
            }
        }

        private bool ForgetAbandoned(string cid)
        {
            lock (_abandonedCids)
            {
                // The cid stays in _abandonedOrder until evicted; removing it from the set is
                // enough, and eviction of a cid that is no longer in the set is a no-op.
                return _abandonedCids.Remove(cid);
            }
        }

        private async Task SendCancelAsync(string cid, string eventName)
        {
            try
            {
                await WriteAsync(new MessageEnvelope(eventName, (object?)null)
                {
                    Cid = cid,
                    Type = MessageEnvelope.MessageTypeCancel,
                }).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort: the connection may already be gone, which cancels the work anyway.
            }
        }

        // ---- server role ----------------------------------------------------------------

        private async Task RunServerAsync(CancellationToken shutdownToken, string fatalErrorMessage)
        {
            // Trips on end of stream, a fatal error or shutdown, so handlers see the client go away.
            using var lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, _abortCts.Token);
            var queue = new WorkQueue(ServerQueueCapacity);
            var processor = ProcessAsync(queue, lifetimeCts, shutdownToken);
            var reader = new BoundedLineReader(_stream, _maxMessageSizeBytes);
            Exception? fatal = null;

            try
            {
                while (!lifetimeCts.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(lifetimeCts.Token).ConfigureAwait(false);
                    if (line == null)
                    {
                        break;
                    }

                    MessageEnvelope message;
                    try
                    {
                        message = MessageEnvelope.Deserialize(line);
                    }
                    catch (Exception ex) when (ReceiveLoopErrors.IsRecoverableParseFailure(ex))
                    {
                        // Queued rather than raised here, so it keeps its place relative to the
                        // messages before it.
                        await queue.AddAsync(new WorkItem(ex), lifetimeCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (message.Caps != null && Interlocked.Exchange(ref _helloSent, 1) == 0)
                    {
                        // The client proved it is 1.4+, so it understands hello. Written before
                        // the request that carried the caps can be answered.
                        await WriteAsync(new MessageEnvelope(string.Empty, (object?)null)
                        {
                            Type = MessageEnvelope.MessageTypeHello,
                            Caps = LocalCaps,
                        }, lifetimeCts.Token).ConfigureAwait(false);
                    }

                    if (message.Type == MessageEnvelope.MessageTypeCancel)
                    {
                        CancelInflight(message.Cid);
                        continue;
                    }

                    if (message.Type == MessageEnvelope.MessageTypeHello)
                    {
                        continue;
                    }

                    RequestState? request = null;
                    if (message.Type == MessageEnvelope.MessageTypeRequest && message.Cid != null)
                    {
                        if (message.EventName == null)
                        {
                            // Valid JSON but not a valid request; as recoverable as a parse error.
                            await queue.AddAsync(new WorkItem(new FormatException("Request has a null eventName.")),
                                lifetimeCts.Token).ConfigureAwait(false);
                            continue;
                        }

                        request = new RequestState(message.Cid, CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token));
                        request.Registered = _inflight.TryAdd(message.Cid, request);
                    }

                    await queue.AddAsync(new WorkItem(message, request), lifetimeCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown, or the processor stopped.
            }
            catch (Exception ex)
            {
                fatal = ex;
            }
            finally
            {
                lifetimeCts.Cancel();
                queue.Complete();
            }

            // Everything read before the end of the stream is still delivered, in order, as it
            // was in 1.3, and only then is a fatal read error reported.
            await processor.ConfigureAwait(false);

            // After a send timeout the read fails too, and the timeout was already reported.
            if (fatal != null && !IsAborted)
            {
                _onError(fatalErrorMessage, fatal);
            }
        }

        private void CancelInflight(string? cid)
        {
            if (cid == null || !_inflight.TryGetValue(cid, out var request))
            {
                return;
            }

            request.CancelledByPeer = true;

            // Off the read loop: Cancel() runs the handler's token callbacks synchronously.
            _ = Task.Run(() =>
            {
                try
                {
                    request.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Finished in the meantime.
                }
            });
        }

        private async Task ProcessAsync(WorkQueue queue, CancellationTokenSource lifetimeCts, CancellationToken shutdownToken)
        {
            // Yield first so the read loop starts before this one runs.
            await Task.Yield();

            var running = new List<Task>();
            using var limiter = new SemaphoreSlim(_maxConcurrentRequests, _maxConcurrentRequests);

            try
            {
                while (true)
                {
                    var item = await queue.TakeAsync(shutdownToken).ConfigureAwait(false);
                    if (item == null)
                    {
                        break;
                    }

                    if (item.ParseError != null)
                    {
                        _onError(item.ParseError.Message, item.ParseError);
                        continue;
                    }

                    var message = item.Message!;
                    var request = item.Request;
                    var handler = request != null ? _resolveHandler!(message.EventName) : null;

                    if (request != null && handler == null && !_hasMessageSubscribers!())
                    {
                        // Nothing in this server can ever answer, so the caller shouldn't have to
                        // wait for its timeout to find out.
                        await RejectUnhandledAsync(message, request, shutdownToken).ConfigureAwait(false);
                        continue;
                    }

                    if (request == null || handler == null)
                    {
                        if (request != null)
                        {
                            Finish(request);
                        }

                        _onMessage(message);
                        continue;
                    }

                    if (_maxConcurrentRequests == 1)
                    {
                        await HandleRequestAsync(message, request, handler, shutdownToken).ConfigureAwait(false);
                        continue;
                    }

                    await limiter.WaitAsync(shutdownToken).ConfigureAwait(false);
                    running.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await HandleRequestAsync(message, request, handler, shutdownToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            limiter.Release();
                        }
                    }));

                    if (running.Count > _maxConcurrentRequests * 2)
                    {
                        running.RemoveAll(t => t.IsCompleted);
                    }
                }
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                // Server stopping.
            }
            catch (Exception ex)
            {
                // A bug here must not leave the reader blocked on a full queue.
                lifetimeCts.Cancel();
                _onError("Error in HandleClientAsync", ex);
            }
            finally
            {
                await Task.WhenAll(running).ConfigureAwait(false);
            }
        }

        private async Task RejectUnhandledAsync(MessageEnvelope request, RequestState state, CancellationToken shutdownToken)
        {
            try
            {
                if (!state.CancelledByPeer)
                {
                    await WriteResponseAsync(new MessageEnvelope(request.EventName, (object?)null)
                    {
                        Cid = request.Cid,
                        Type = MessageEnvelope.MessageTypeErrorResponse,
                        Error = new MessageError
                        {
                            Code = RequestFailedException.NoHandlerCode,
                            Message = $"The server has no handler for '{request.EventName}'.",
                        },
                    }, shutdownToken).ConfigureAwait(false);
                }
            }
            finally
            {
                Finish(state);
            }
        }

        private async Task WriteResponseAsync(MessageEnvelope response, CancellationToken shutdownToken)
        {
            try
            {
                await WriteAsync(response, shutdownToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                // Server stopping.
            }
            catch (Exception) when (IsAborted)
            {
                // A send timed out, which was already reported.
            }
            catch (Exception ex)
            {
                _onError("Error in HandleClientAsync", ex);
            }
        }

        private async Task HandleRequestAsync(MessageEnvelope request, RequestState state,
            Func<IEventMessage, RequestContext, Task<object?>> handler, CancellationToken shutdownToken)
        {
            try
            {
                if (state.CancelledByPeer)
                {
                    return;
                }

                MessageEnvelope response;
                try
                {
                    var context = new RequestContext(ClientId!, state.Cts.Token);
                    var result = await handler(new EventMessage(request.EventName, request.PayloadValue), context).ConfigureAwait(false);
                    response = new MessageEnvelope(request.EventName, result)
                    {
                        Cid = request.Cid,
                        Type = MessageEnvelope.MessageTypeResponse,
                    };
                }
                catch (OperationCanceledException) when (state.Cts.IsCancellationRequested)
                {
                    // Cancelled by the client, a disconnect or shutdown: nobody wants the reply.
                    return;
                }
                catch (Exception ex)
                {
                    response = new MessageEnvelope(request.EventName, (object?)null)
                    {
                        Cid = request.Cid,
                        Type = MessageEnvelope.MessageTypeErrorResponse,
                        Error = new MessageError { Code = ex.GetType().Name, Message = ex.Message },
                    };
                }

                if (state.CancelledByPeer)
                {
                    return;
                }

                await WriteResponseAsync(response, shutdownToken).ConfigureAwait(false);
            }
            finally
            {
                Finish(state);
            }
        }

        private void Finish(RequestState state)
        {
            if (state.Registered)
            {
                ((ICollection<KeyValuePair<string, RequestState>>)_inflight)
                    .Remove(new KeyValuePair<string, RequestState>(state.Cid, state));
            }

            state.Cts.Dispose();
        }

        private sealed class RequestState
        {
            public RequestState(string cid, CancellationTokenSource cts)
            {
                Cid = cid;
                Cts = cts;
            }

            public string Cid { get; }
            public CancellationTokenSource Cts { get; }
            public bool Registered { get; set; }
            public volatile bool CancelledByPeer;
        }

        private sealed class WorkItem
        {
            public WorkItem(MessageEnvelope message, RequestState? request)
            {
                Message = message;
                Request = request;
            }

            public WorkItem(Exception parseError)
            {
                ParseError = parseError;
            }

            public MessageEnvelope? Message { get; }
            public RequestState? Request { get; }
            public Exception? ParseError { get; }
        }

        // A bounded single-producer, single-consumer async queue. System.Threading.Channels would
        // do, but it is an extra package on net48.
        private sealed class WorkQueue
        {
            private readonly Queue<WorkItem> _items = new Queue<WorkItem>();
            private readonly SemaphoreSlim _available = new SemaphoreSlim(0);
            private readonly SemaphoreSlim _space;

            public WorkQueue(int capacity)
            {
                _space = new SemaphoreSlim(capacity, capacity);
            }

            public async Task AddAsync(WorkItem item, CancellationToken cancellationToken)
            {
                await _space.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (_items)
                {
                    _items.Enqueue(item);
                }

                _available.Release();
            }

            // Called once, by the producer, after its last AddAsync.
            public void Complete()
            {
                _available.Release();
            }

            public async Task<WorkItem?> TakeAsync(CancellationToken cancellationToken)
            {
                await _available.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (_items)
                {
                    if (_items.Count == 0)
                    {
                        return null;
                    }

                    var item = _items.Dequeue();
                    _space.Release();
                    return item;
                }
            }
        }
    }
}
