using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HRpc.Core;
using HRpc.Interfaces;
using HRpc.Models;

namespace HRpc.Tests
{
    /// <summary>Tests for the features and changed defaults in 2.0.</summary>
    [TestClass]
    public class V20FeatureTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        // ---- BindAddress -----------------------------------------------------------------

        [TestMethod]
        [Timeout(20000)]
        public async Task BindAddress_DefaultsToLoopback()
        {
            Assert.AreEqual(IPAddress.Loopback, new Server().BindAddress);

            var server = new TcpServer();
            Assert.AreEqual(IPAddress.Loopback, server.BindAddress);
            await server.StartAsync(FreePort());
            Assert.AreEqual(IPAddress.Loopback, ListeningOn(server));
            await server.StopAsync();

            server.BindAddress = IPAddress.Any;
            await server.StartAsync(FreePort());
            Assert.AreEqual(IPAddress.Any, ListeningOn(server));
            await server.StopAsync();
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task BindAddress_Loopback_ServesThisMachineOnly()
        {
            var port = FreePort();
            using var server = new Server { TransportType = TransportType.Tcp };
            server.OnRequest("Echo", msg => Task.FromResult<object?>(msg.GetPayloadAsString()));
            await server.StartAsync(port.ToString());

            var inner = (TcpServer)typeof(Server)
                .GetField("_tcpServer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(server)!;
            Assert.AreEqual(IPAddress.Loopback, ListeningOn(inner));

            using (var client = new Connection { TransportType = TransportType.Tcp })
            {
                await client.ConnectAsync("127.0.0.1:" + port);
                var reply = await client.SendAndWaitAsync(new EventMessage("Echo", "local"), Wait);
                Assert.AreEqual("local", reply.GetPayloadAsString());
                await client.CloseAsync();
            }

            // Through a network interface, as another machine would arrive. Skipped offline.
            var external = ExternalAddress();
            if (external != null)
            {
                using var probe = new TcpClient();
                var connect = probe.ConnectAsync(external, port);
                await Task.WhenAny(connect, Task.Delay(3000));
                Assert.IsFalse(connect.Status == TaskStatus.RanToCompletion, $"Reachable through {external}.");
                _ = connect.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }

            await server.StopAsync();
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task BindAddress_IPv6Loopback_AcceptsIPv6Clients()
        {
            if (!Socket.OSSupportsIPv6 || !HasIPv6Loopback())
            {
                Assert.Inconclusive("IPv6 is not available on this machine.");
            }

            var port = FreePort();
            var server = new TcpServer { BindAddress = IPAddress.IPv6Loopback };
            server.OnRequest("Echo", msg => Task.FromResult<object?>(msg.GetPayloadAsString()));
            await server.StartAsync(port);

            using (var client = new Connection { TransportType = TransportType.Tcp })
            {
                await client.ConnectAsync("[::1]:" + port);
                var reply = await client.SendAndWaitAsync(new EventMessage("Echo", "six"), Wait);
                Assert.AreEqual("six", reply.GetPayloadAsString());
                await client.CloseAsync();
            }

            await server.StopAsync();
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task BindAddress_NotOnThisMachine_FailsStart_AndServerCanStartAfterwards()
        {
            // 192.0.2.0/24 is reserved for documentation, so no machine has this address.
            var server = new TcpServer { BindAddress = IPAddress.Parse("192.0.2.1") };
            await Assert.ThrowsExceptionAsync<SocketException>(async () => await server.StartAsync(FreePort()));

            server.BindAddress = IPAddress.Loopback;
            await server.StartAsync(FreePort());
            Assert.AreEqual(IPAddress.Loopback, ListeningOn(server));
            await server.StopAsync();
        }

        [TestMethod]
        public void BindAddress_RejectsNull()
        {
            Assert.ThrowsException<ArgumentNullException>(() => new Server().BindAddress = null!);
            Assert.ThrowsException<ArgumentNullException>(() => new TcpServer().BindAddress = null!);
        }

        [TestMethod]
        [DataRow("9000")]
        [DataRow(":9000")]
        [DataRow("localhost")]
        [DataRow("localhost:port")]
        [DataRow("::1:9000")]
        [DataRow("[::1]")]
        [DataRow("[]:9000")]
        [DataRow("[::1]]:9000")]
        [DataRow("[:9000")]
        [DataRow("[localhost]:9000")]
        [DataRow("[127.0.0.1]:9000")]
        public async Task Connection_RejectsMalformedTcpTargets(string target)
        {
            using var client = new Connection { TransportType = TransportType.Tcp };
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => client.ConnectAsync(target));
        }

        [TestMethod]
        [DataRow(TransportType.Tcp)]
        [DataRow(TransportType.Pipe)]
        public async Task Close_AfterFailedConnect_DoesNotRaiseDisconnected(TransportType transport)
        {
            using var client = new Connection { TransportType = transport };
            var disconnects = 0;
            client.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var target = transport == TransportType.Tcp ? "127.0.0.1:" + FreePort() : "hrpc-" + Guid.NewGuid().ToString("N").Substring(0, 8);

            try
            {
                await client.ConnectAsync(target, cts.Token);
                Assert.Fail("Nothing is listening, so connecting should fail.");
            }
            catch (Exception ex) when (ex is not AssertFailedException)
            {
            }

            await client.CloseAsync();
            Assert.AreEqual(0, disconnects);
        }

        // ---- SendTimeout and cancellable sends ------------------------------------------

        [TestMethod]
        [Timeout(30000)]
        public async Task SendTimeout_ClientNotReading_IsDisconnected_AndOthersKeepWorking()
        {
            var port = FreePort();
            using var server = new Server { TransportType = TransportType.Tcp, SendTimeout = TimeSpan.FromMilliseconds(500) };
            server.OnRequest("Echo", msg => Task.FromResult<object?>(msg.GetPayloadAsString()));
            var events = new ServerEvents(server);
            await server.StartAsync(port.ToString());

            using var stuck = new RawTcpClient(port);
            var stuckId = await events.NextConnected();
            using var good = new Connection { TransportType = TransportType.Tcp, MaxMessageSizeBytes = 64_000_000 };
            await good.ConnectAsync("127.0.0.1:" + port);
            await events.NextConnected();

            var reached = 2;
            for (var i = 0; i < 6 && reached == 2; i++)
            {
                reached = await server.BroadcastAsync(new EventMessage("Big", HugePayload)).WithTimeout(TimeSpan.FromSeconds(15));
            }

            Assert.AreEqual(1, reached);
            Assert.AreEqual(stuckId, await events.Disconnected.Task.WithTimeout(Wait));
            Assert.AreEqual("hi", (await good.SendAndWaitAsync(new EventMessage("Echo", "hi"), Wait)).GetPayloadAsString());
            Assert.IsFalse(server.ConnectedClients.Contains(stuckId));

            // Reported once, not once per failed read and write.
            Assert.AreEqual(1, events.Errors.Count, string.Join("; ", events.Errors));
            Assert.IsInstanceOfType(events.Errors.Single(), typeof(TimeoutException));
            await good.CloseAsync();
            await server.StopAsync().WithTimeout(Wait);
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task SendTimeout_Pipe_SendAsyncThrowsTimeoutException()
        {
            var name = "hrpc-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            using var server = new Server { TransportType = TransportType.Pipe, SendTimeout = TimeSpan.FromMilliseconds(500) };
            var events = new ServerEvents(server);
            await server.StartAsync(name);

            using var stuck = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await stuck.ConnectAsync(5000);
            var id = await events.NextConnected();

            var blocked = server.SendAsync(id, new EventMessage("Big", HugePayload));
            var queued = server.SendAsync(id, new EventMessage("Queued", "x"));
            await Assert.ThrowsExceptionAsync<TimeoutException>(() => blocked.WithTimeout(Wait));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => queued.WithTimeout(Wait));
            Assert.AreEqual(id, await events.Disconnected.Task.WithTimeout(Wait));
            Assert.AreEqual(1, events.Errors.Count, string.Join("; ", events.Errors));
            await server.StopAsync().WithTimeout(Wait);
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task SendTimeout_CoversResponses()
        {
            var port = FreePort();
            using var server = new Server { TransportType = TransportType.Tcp, SendTimeout = TimeSpan.FromMilliseconds(500) };
            server.OnRequest("Big", _ => Task.FromResult<object?>(HugePayload));
            var events = new ServerEvents(server);
            await server.StartAsync(port.ToString());

            using var stuck = new RawTcpClient(port);
            for (var i = 0; i < 6; i++)
            {
                await stuck.WriteLineAsync("{\"version\":2,\"type\":\"request\",\"cid\":\"" + i + "\",\"eventName\":\"Big\",\"payload\":null}");
            }

            await events.Disconnected.Task.WithTimeout(TimeSpan.FromSeconds(15));
            Assert.AreEqual(1, events.Errors.Count, string.Join("; ", events.Errors));
            Assert.IsInstanceOfType(events.Errors.Single(), typeof(TimeoutException));
            await server.StopAsync().WithTimeout(Wait);
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task SendTimeout_InitialMessage_IsCovered()
        {
            var name = "hrpc-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            using var server = new PipeServer
            {
                SendTimeout = TimeSpan.FromMilliseconds(500),
                InitialMessage = new EventMessage("Welcome", HugePayload),
            };
            var events = new ServerEvents(server);
            await server.StartAsync(name);

            using var stuck = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await stuck.ConnectAsync(5000);
            await events.Disconnected.Task.WithTimeout(Wait);
            Assert.AreEqual(1, events.Errors.Count, string.Join("; ", events.Errors));
            await server.StopAsync().WithTimeout(Wait);
        }

        [TestMethod]
        public void SendTimeout_Validates()
        {
            Assert.IsNull(new Server().SendTimeout);
            foreach (var bad in new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(-1), TimeSpan.MaxValue })
            {
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => new Server().SendTimeout = bad);
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => new TcpServer().SendTimeout = bad);
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => new PipeServer().SendTimeout = bad);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task ServerSend_Cancelled_StopsWaiting_AndKeepsTheFramingIntact()
        {
            var port = FreePort();
            using var server = new Server { TransportType = TransportType.Tcp };
            var events = new ServerEvents(server);
            await server.StartAsync(port.ToString());
            using var slow = new RawTcpClient(port);
            var id = await events.NextConnected();

            // Fill the socket until a send is really stuck (Windows buffers the first one whole).
            var fillers = new List<Task>();
            do
            {
                fillers.Add(server.SendAsync(id, new EventMessage("Filler", HugePayload)));
                await Task.WhenAny(fillers.Last(), Task.Delay(1000));
            }
            while (fillers.Last().IsCompleted && fillers.Count < 5);
            Assert.IsFalse(fillers.Last().IsCompleted, "Expected a send to block.");

            using var cts = new CancellationTokenSource(200);
            var send = server.SendAsync(id, new EventMessage("Abandoned", "x"), cts.Token);
            var broadcast = server.BroadcastAsync(new EventMessage("Abandoned", "x"), cts.Token);
            await ThrowsCancelled(send);
            await ThrowsCancelled(broadcast);

            // The client is still connected, gets the started messages whole, and never sees the
            // abandoned ones.
            var after = server.SendAsync(id, new EventMessage("After", "x"));
            foreach (var _ in fillers)
            {
                Assert.AreEqual("Filler", MessageEnvelope.Deserialize(await slow.ReadLineAsync()).EventName);
            }

            Assert.AreEqual("After", MessageEnvelope.Deserialize(await slow.ReadLineAsync()).EventName);
            await after;
            await Task.WhenAll(fillers);
            await server.StopAsync();
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task ClientSend_Cancelled_WhileWriting_StillDeliversTheMessage()
        {
            using var peer = new RawTcpPeer();
            var client = new TcpConnection();
            var accept = peer.AcceptAsync();
            await client.ConnectAsync("127.0.0.1", peer.Port);
            await accept;

            using var already = new CancellationTokenSource();
            already.Cancel();
            await ThrowsCancelled(client.SendAsync(new EventMessage("Never", "x"), already.Token));

            var started = 0;
            var cancelled = false;
            while (!cancelled && started < 6)
            {
                using var cts = new CancellationTokenSource(500);
                started++;
                try
                {
                    await client.SendAsync(new EventMessage("Big", HugePayload), cts.Token).WithTimeout(Wait);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
            }

            Assert.IsTrue(cancelled);
            var after = client.SendAsync(new EventMessage("After", "x"));
            for (var i = 0; i < started; i++)
            {
                Assert.AreEqual("Big", MessageEnvelope.Deserialize(await peer.ReadLineAsync()).EventName);
            }

            Assert.AreEqual("After", MessageEnvelope.Deserialize(await peer.ReadLineAsync()).EventName);
            await after;
            await client.CloseAsync();
        }

        // ---- NoHandler -------------------------------------------------------------------

        [TestMethod]
        [Timeout(20000)]
        [DataRow(TransportType.Tcp, 1)]
        [DataRow(TransportType.Tcp, 4)]
        [DataRow(TransportType.Pipe, 1)]
        public async Task UnknownRequest_WithNoSubscriber_FailsAtOnce(TransportType transport, int concurrency)
        {
            var target = transport == TransportType.Tcp ? FreePort().ToString() : "hrpc-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            using var server = new Server { TransportType = transport, MaxConcurrentRequests = concurrency };
            server.OnRequest("Known", _ => Task.FromResult<object?>("yes"));
            await server.StartAsync(target);
            using var client = new Connection { TransportType = transport };
            await client.ConnectAsync(transport == TransportType.Tcp ? "127.0.0.1:" + target : target);

            var error = await Assert.ThrowsExceptionAsync<RequestFailedException>(
                () => client.SendAndWaitAsync(new EventMessage("Typo", ""), TimeSpan.FromMinutes(1)).WithTimeout(Wait));
            Assert.AreEqual(RequestFailedException.NoHandlerCode, error.Code);
            StringAssert.Contains(error.Message, "Typo");
            Assert.AreEqual("yes", (await client.SendAndWaitAsync(new EventMessage("Known", ""), Wait)).GetPayloadAsString());

            await client.CloseAsync();
            await server.StopAsync();
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task UnknownRequest_WithSubscriber_GoesToMessageReceived()
        {
            var port = FreePort();
            using var server = new Server { TransportType = TransportType.Tcp };
            await server.StartAsync(port.ToString());

            // Subscribed after the start: the check is made per request.
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MessageReceived += (_, e) => received.TrySetResult(e.Message.EventName);
            using var client = new Connection { TransportType = TransportType.Tcp };
            await client.ConnectAsync("127.0.0.1:" + port);

            await Assert.ThrowsExceptionAsync<TimeoutException>(
                () => client.SendAndWaitAsync(new EventMessage("Ask", ""), TimeSpan.FromMilliseconds(300)));
            Assert.AreEqual("Ask", await received.Task.WithTimeout(Wait));
            await client.CloseAsync();
            await server.StopAsync();
        }

        // ---- disposal --------------------------------------------------------------------

        [TestMethod]
        [Timeout(20000)]
        public async Task TcpServer_Dispose_ReleasesThePort_AndCannotRestart()
        {
            var port = FreePort();
            var server = new TcpServer();
            await server.StartAsync(port);
            server.Dispose();
            server.Dispose();

            var next = new TcpServer();
            await next.StartAsync(port);
            await next.StopAsync();
            await Assert.ThrowsExceptionAsync<ObjectDisposedException>(async () => await server.StartAsync(port));
        }

#if !NETFRAMEWORK
        [TestMethod]
        [Timeout(20000)]
        [DataRow(TransportType.Tcp)]
        [DataRow(TransportType.Pipe)]
        public async Task AwaitUsing_ClosesBothSides(TransportType transport)
        {
            var target = transport == TransportType.Tcp ? FreePort().ToString() : "hrpc-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var disconnected = 0;
            var finished = false;
            Server stopped;
            await using (var server = new Server { TransportType = transport, MaxConcurrentRequests = 2 })
            {
                stopped = server;
                var running = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                server.OnRequest("Slow", async _ =>
                {
                    running.TrySetResult(true);
                    await Task.Delay(300);
                    finished = true;
                    return null;
                });
                await server.StartAsync(target);

                var client = new Connection { TransportType = transport };
                client.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);
                await using (client)
                {
                    await client.ConnectAsync(transport == TransportType.Tcp ? "127.0.0.1:" + target : target);
                    var request = client.SendAndWaitAsync(new EventMessage("Slow", ""), Wait);
                    _ = request.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    await running.Task.WithTimeout(Wait);
                }

                Assert.IsFalse(client.IsConnected);
                Assert.AreEqual(1, disconnected);
            }

            Assert.IsTrue(finished, "DisposeAsync must wait for running handlers.");
            Assert.AreEqual(0, stopped.ConnectedClients.Count);
        }

        [TestMethod]
        [Timeout(20000)]
        public async Task DisposeAsync_WhenNeverStarted_OrTwice_DoesNothing()
        {
            foreach (var server in new IServer[] { new Server(), new TcpServer(), new PipeServer() })
            {
                await server.DisposeAsync();
                await server.DisposeAsync();
            }

            foreach (var connection in new IConnection[] { new Connection(), new TcpConnection(), new PipeConnection() })
            {
                var events = 0;
                connection.Disconnected += (_, _) => events++;
                connection.ErrorOccurred += (_, _) => events++;
                await connection.DisposeAsync();
                await connection.DisposeAsync();
                Assert.AreEqual(0, events);
            }
        }
#endif

        // ---- interfaces ------------------------------------------------------------------

        [TestMethod]
        [Timeout(20000)]
        public async Task Interfaces_CoverEveryTransport_AndEventDispatcherTakesTheFacade()
        {
            var name = "hrpc-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            using IPipeServer server = new PipeServer();
            await server.StartAsync(name);
            var connected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, e) => connected.TrySetResult(e.ClientId!);

            var facade = new Connection { TransportType = TransportType.Pipe };
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using IConnection client = facade;
            using var subscription = new EventDispatcher().Subscribe(client, "News", m => received.TrySetResult(m.GetPayloadAsString()));
            await facade.ConnectAsync(name);

            await server.SendAsync(await connected.Task.WithTimeout(Wait), new EventMessage("News", "hello"));
            Assert.AreEqual("hello", await received.Task.WithTimeout(Wait));
            await client.CloseAsync();
            await server.StopAsync();
        }

        // ---- helpers ---------------------------------------------------------------------

        private static readonly string HugePayload = new string('x', 8_000_000);

        private static async Task ThrowsCancelled(Task task)
        {
            try
            {
                await task.WithTimeout(Wait);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Assert.Fail("Expected the send to be cancelled.");
        }

        private sealed class ServerEvents
        {
            private readonly ConcurrentQueue<string> _connected = new ConcurrentQueue<string>();
            private readonly SemaphoreSlim _arrived = new SemaphoreSlim(0);

            public ServerEvents(IServer server)
            {
                server.ClientConnected += (_, e) =>
                {
                    _connected.Enqueue(e.ClientId!);
                    _arrived.Release();
                };
                server.ClientDisconnected += (_, e) => Disconnected.TrySetResult(e.ClientId!);
                server.ErrorOccurred += (_, e) => Errors.Enqueue(e.Ex ?? new Exception(e.Message));
            }

            public ConcurrentQueue<Exception> Errors { get; } = new ConcurrentQueue<Exception>();

            public TaskCompletionSource<string> Disconnected { get; } =
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<string> NextConnected()
            {
                Assert.IsTrue(await _arrived.WaitAsync(Wait), "No client connected.");
                Assert.IsTrue(_connected.TryDequeue(out var id));
                return id!;
            }
        }

        private static IPAddress ListeningOn(TcpServer server)
        {
            var listener = (TcpListener)typeof(TcpServer)
                .GetField("_listener", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(server)!;
            return ((IPEndPoint)listener.LocalEndpoint).Address;
        }

        private static IPAddress? ExternalAddress()
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        }

        private static bool HasIPv6Loopback()
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(a => a.Address.Equals(IPAddress.IPv6Loopback));
        }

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
