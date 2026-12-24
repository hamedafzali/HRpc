using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HRpc.Core;
using HRpc.Models;

namespace HRpc.Tests
{
    /// <summary>Regression tests for the reliability fixes in 1.4.2.</summary>
    [TestClass]
    public class V142ReliabilityTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        // Larger than any socket or pipe buffer, so writing it blocks until the peer reads.
        private static readonly string HugePayload = new string('x', 20_000_000);

        // ---- Dispose stops the server ----------------------------------------------------

        [TestMethod]
        [Timeout(20000)]
        [DataRow(TransportType.Tcp)]
        [DataRow(TransportType.Pipe)]
        public async Task Server_Dispose_DisconnectsClientsAndStopsAccepting(TransportType transport)
        {
            var target = transport == TransportType.Tcp ? FreePort().ToString() : NewPipeName();
            var address = transport == TransportType.Tcp ? "127.0.0.1:" + target : target;

            var server = new Server { TransportType = transport };
            server.OnRequest("Echo", msg => Task.FromResult<object?>(msg.GetPayloadAsString()));
            await server.StartAsync(target);

            using var client = new Connection { TransportType = transport };
            var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += (_, _) => disconnected.TrySetResult(true);
            await client.ConnectAsync(address);
            await client.SendAndWaitAsync(new EventMessage("Echo", "x"), Wait);

            server.Dispose();

            Assert.IsTrue(await disconnected.Task.WithTimeout(Wait));
            await Task.Delay(300);

            using var late = new Connection { TransportType = transport };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var served = true;
            try
            {
                await late.ConnectAsync(address, cts.Token);
                await late.SendAndWaitAsync(new EventMessage("Echo", "x"), TimeSpan.FromSeconds(1));
            }
            catch (Exception)
            {
                served = false;
            }

            Assert.IsFalse(served, "A disposed server must not serve new clients.");
        }

        [TestMethod]
        [Timeout(20000)]
        [DataRow(TransportType.Tcp)]
        [DataRow(TransportType.Pipe)]
        public async Task Server_Dispose_CancelsHandlers_AndDoesNotWaitForThem(TransportType transport)
        {
            var target = transport == TransportType.Tcp ? FreePort().ToString() : NewPipeName();
            var address = transport == TransportType.Tcp ? "127.0.0.1:" + target : target;
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var server = new Server { TransportType = transport };
            server.OnRequest("Slow", async (_, context) =>
            {
                // Cancellation callbacks run synchronously on whoever cancels; a slow one must
                // not hold up Dispose.
                using var registration = context.CancellationToken.Register(() =>
                {
                    Thread.Sleep(2000);
                    cancelled.TrySetResult(true);
                });
                started.TrySetResult(true);
                await cancelled.Task;
                return null;
            });
            await server.StartAsync(target);

            using var client = new Connection { TransportType = transport };
            await client.ConnectAsync(address);
            var pending = client.SendAndWaitAsync(new EventMessage("Slow", "x"), Wait);
            await started.Task.WithTimeout(Wait);

            var stopwatch = Stopwatch.StartNew();
            server.Dispose();
            Assert.IsTrue(stopwatch.ElapsedMilliseconds < 1000, $"Dispose blocked for {stopwatch.ElapsedMilliseconds} ms.");

            Assert.IsTrue(await cancelled.Task.WithTimeout(Wait));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => pending);
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task Server_StartAgainOnSamePort_ReplacesTheFirstServer()
        {
            var port = FreePort();
            using var server = new Server { TransportType = TransportType.Tcp };
            server.OnRequest("Echo", msg => Task.FromResult<object?>(msg.GetPayloadAsString()));
            await server.StartAsync(port.ToString());
            await server.StartAsync(port.ToString());

            using var client = new Connection { TransportType = TransportType.Tcp };
            await client.ConnectAsync("127.0.0.1:" + port);
            var reply = await client.SendAndWaitAsync(new EventMessage("Echo", "again"), Wait);
            Assert.AreEqual("again", reply.GetPayloadAsString());
            await server.StopAsync();
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task Server_DisposeAfterStop_AndTwice_IsHarmless()
        {
            foreach (var transport in new[] { TransportType.Tcp, TransportType.Pipe })
            {
                var server = new Server { TransportType = transport };
                await server.StartAsync(transport == TransportType.Tcp ? FreePort().ToString() : NewPipeName());
                await server.StopAsync();
                server.Dispose();
                server.Dispose();
            }

            var pipeServer = new PipeServer();
            await pipeServer.StartAsync(NewPipeName());
            var errors = new ConcurrentQueue<string>();
            pipeServer.ErrorOccurred += (_, e) => errors.Enqueue(e.Message);
            pipeServer.Dispose();
            pipeServer.Dispose();
            await Task.Delay(300);
            Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
            await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => pipeServer.StartAsync(NewPipeName()));
        }

        // ---- accept loop survives errors -------------------------------------------------

        [TestMethod]
        [Timeout(20000)]
        public async Task TcpServer_FailedAccept_IsReported_AndServerKeepsAccepting()
        {
            var port = FreePort();
            var server = new TcpServer();
            var errors = new ConcurrentQueue<Exception?>();
            server.ErrorOccurred += (_, e) => errors.Enqueue(e.Ex);
            server.OnRequest("Echo", msg => Task.FromResult<object?>(msg.GetPayloadAsString()));

            var failures = 3;
            var field = typeof(TcpServer).GetField("_accept", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var accept = (Func<TcpListener, CancellationToken, Task<TcpClient>>)field.GetValue(server)!;
            field.SetValue(server, new Func<TcpListener, CancellationToken, Task<TcpClient>>((listener, token) =>
                Interlocked.Decrement(ref failures) >= 0
                    ? Task.FromException<TcpClient>(new SocketException((int)SocketError.TooManyOpenSockets))
                    : accept(listener, token)));

            await server.StartAsync(port);
            var client = new TcpConnection();
            await client.ConnectAsync("127.0.0.1", port);
            var reply = await client.SendAndWaitAsync(new EventMessage("Echo", "alive"), Wait);

            Assert.AreEqual("alive", reply.GetPayloadAsString());
            Assert.AreEqual(3, errors.Count(e => e is SocketException));
            await client.CloseAsync();
            await server.StopAsync();
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task PipeServer_FailedPipeCreation_IsReported_AndServerKeepsAccepting()
        {
            var pipeName = NewPipeName();
            var server = new PipeServer();
            var errors = new ConcurrentQueue<Exception?>();
            server.ErrorOccurred += (_, e) => errors.Enqueue(e.Ex);
            server.OnRequest("Echo", msg => Task.FromResult<object?>(msg.GetPayloadAsString()));

            // The first instance is created by StartAsync itself; fail the next few.
            var calls = 0;
            var field = typeof(PipeServer).GetField("_createPipe", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var create = (Func<string, bool, NamedPipeServerStream>)field.GetValue(server)!;
            field.SetValue(server, new Func<string, bool, NamedPipeServerStream>((name, currentUserOnly) =>
            {
                var call = Interlocked.Increment(ref calls);
                return call >= 2 && call <= 4
                    ? throw new System.IO.IOException("Too many open files")
                    : create(name, currentUserOnly);
            }));

            await server.StartAsync(pipeName);
            var clients = new System.Collections.Generic.List<PipeConnection>();
            for (var i = 0; i < 4; i++)
            {
                // Kept open: on Unix the listening socket lives only as long as some instance.
                var client = new PipeConnection();
                clients.Add(client);
                using var cts = new CancellationTokenSource(Wait);
                await client.ConnectAsync(pipeName, cts.Token);
                var reply = await client.SendAndWaitAsync(new EventMessage("Echo", "alive"), Wait);
                Assert.AreEqual("alive", reply.GetPayloadAsString());
            }

            foreach (var client in clients)
            {
                await client.CloseAsync();
            }

            Assert.AreEqual(3, errors.Count(e => e?.Message == "Too many open files"));
            await server.StopAsync();
        }

        // ---- the request timeout covers sending ------------------------------------------

        [TestMethod]
        [Timeout(20000)]
        public async Task SendAndWait_PeerNotReading_TimesOut_AndFramingSurvives()
        {
            using var peer = new RawTcpPeer();
            var client = new TcpConnection { MaxMessageSizeBytes = 64_000_000 };
            var accept = peer.AcceptAsync();
            await client.ConnectAsync("127.0.0.1", peer.Port);
            await accept;

            var first = client.SendAndWaitAsync(new EventMessage("First", HugePayload), TimeSpan.FromMilliseconds(500));
            await Assert.ThrowsExceptionAsync<TimeoutException>(() => first.WithTimeout(Wait));

            // Windows buffers one oversized send whole, so "First" may not be stuck there. Send
            // until something is, which means the write lock is held.
            var fillers = new System.Collections.Generic.List<Task>();
            do
            {
                fillers.Add(client.SendAsync(new EventMessage("Filler", HugePayload)));
                await Task.WhenAny(fillers.Last(), Task.Delay(1000));
            }
            while (fillers.Last().IsCompleted && fillers.Count < 5);
            Assert.IsFalse(fillers.Last().IsCompleted, "Expected a send to block.");

            var queued = client.SendAndWaitAsync(new EventMessage("Queued", "x"), TimeSpan.FromMilliseconds(500));
            await Assert.ThrowsExceptionAsync<TimeoutException>(() => queued.WithTimeout(Wait));

            // Once the peer reads again, every started message arrives whole, the one that never
            // started is not sent, and the connection is still usable.
            var after = client.SendAsync(new EventMessage("After", "x"));
            Assert.AreEqual("First", MessageEnvelope.Deserialize(await peer.ReadLineAsync()).EventName);
            foreach (var _ in fillers)
            {
                Assert.AreEqual("Filler", MessageEnvelope.Deserialize(await peer.ReadLineAsync()).EventName);
            }

            Assert.AreEqual("After", MessageEnvelope.Deserialize(await peer.ReadLineAsync()).EventName);
            await Task.WhenAll(fillers);
            await after;
            await client.CloseAsync();
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task SendAndWait_PeerNotReading_HonorsCancellation()
        {
            using var peer = new RawTcpPeer();
            var client = new TcpConnection();
            var accept = peer.AcceptAsync();
            await client.ConnectAsync("127.0.0.1", peer.Port);
            await accept;

            using var cts = new CancellationTokenSource(300);
            var request = client.SendAndWaitAsync(new EventMessage("Big", HugePayload), TimeSpan.FromMinutes(1), cts.Token);
            await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => request.WithTimeout(Wait));
            await client.CloseAsync();
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task SendAndWait_ConnectionClosedWhileSending_FailsTheRequest()
        {
            using var peer = new RawTcpPeer();
            var client = new TcpConnection();
            var accept = peer.AcceptAsync();
            await client.ConnectAsync("127.0.0.1", peer.Port);
            await accept;

            var request = client.SendAndWaitAsync(new EventMessage("Big", HugePayload), TimeSpan.FromMinutes(1));
            await Task.Delay(200);
            await client.CloseAsync();

            Exception? failure = null;
            try
            {
                await request.WithTimeout(Wait);
            }
            catch (Exception ex) when (!(ex is UnitTestAssertException))
            {
                failure = ex;
            }

            Assert.IsNotNull(failure);
        }

        // ---- null eventName --------------------------------------------------------------

        [TestMethod]
        [Timeout(20000)]
        public async Task Server_RequestWithNullEventName_IsSkipped_AndClientStaysConnected()
        {
            var port = FreePort();
            var server = new TcpServer();
            var errors = new ConcurrentQueue<Exception?>();
            server.ErrorOccurred += (_, e) => errors.Enqueue(e.Ex);
            server.OnRequest("Echo", msg => Task.FromResult<object?>(msg.GetPayloadAsString()));
            await server.StartAsync(port);

            using (var client = new RawTcpClient(port))
            {
                await client.WriteLineAsync("{\"v\":2,\"eventName\":null,\"type\":\"request\",\"cid\":\"1\",\"payload\":1}");
                await client.WriteLineAsync("{\"v\":2,\"eventName\":\"Echo\",\"type\":\"request\",\"cid\":\"2\",\"payload\":\"ok\"}");
                var reply = MessageEnvelope.Deserialize(await client.ReadLineAsync());
                Assert.AreEqual("2", reply.Cid);
                Assert.AreEqual("ok", reply.GetPayloadAsString());
            }

            Assert.AreEqual(1, errors.Count);
            Assert.IsInstanceOfType(errors.Single(), typeof(FormatException));
            await server.StopAsync();
        }

        // ---- PipeServer.StartAsync reports creation failures -----------------------------

        [TestMethod]
        [Timeout(20000)]
        public async Task PipeServer_StartAsync_ThrowsWhenThePipeCannotBeCreated()
        {
            // Over the limit on every OS: 256 characters on Windows, about 104 on Unix.
            var server = new PipeServer();
            Exception? failure = null;
            try
            {
                await server.StartAsync(new string('n', 400));
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            Assert.IsNotNull(failure, "StartAsync must not report success when there is no pipe.");

            // A failed start leaves the server startable.
            await server.StartAsync(NewPipeName());
            await server.StopAsync();
        }

        // Short: macOS allows about 104 characters for the whole socket path.
        private static string NewPipeName() => "h" + Guid.NewGuid().ToString("N").Substring(0, 12);

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
