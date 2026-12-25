# Upgrading from 1.x to 2.0

The wire format has not changed. 2.0 works with 1.x peers in both directions, so you can upgrade
clients and servers separately and in any order.

Most apps need no code changes, but **recompile against 2.0** rather than only replacing the DLL:
some method signatures gained an optional parameter. Then check the two new defaults, because
nothing in the compiler will point at them.

## Check these first: new defaults

### TCP servers accept this machine only

1.x listened on every IPv4 interface. If clients connect from other machines, or from outside the
container the server runs in, they are refused until you set:

```csharp
server.BindAddress = System.Net.IPAddress.Any;
```

### Named pipes connect the same user only

`CurrentUserOnly` is now on for servers and connections. If the two sides run as different users
(for example a desktop app and a Windows service), or only one of them runs elevated, set it to
`false` on both sides:

```csharp
server.CurrentUserOnly = false;
connection.CurrentUserOnly = false;
```

A 1.x process on the other end never checked, so only the 2.0 side needs the setting.

## Other behavior changes

- **A request nobody can answer fails at once.** If a server has no handler for the event name
  and no `MessageReceived` subscriber, the caller gets `RequestFailedException` with code
  `NoHandler`. It used to wait for the whole timeout. Callers on 1.x get this too when the
  server is 2.0. Code that caught `TimeoutException` for this case needs to catch
  `RequestFailedException`.
- **A disposed `TcpServer` cannot be started again**, like `PipeServer` since 1.4.2. Use
  `StopAsync()` if you want to restart it.

## Compile errors you may see

| 1.x | 2.0 |
|-----|-----|
| `Utils.Logger` | Removed; obsolete since 1.3.1. Use your own logger and the `ErrorOccurred` event. |
| `ITcpServer s = new PipeServer()` | Use `IPipeServer`, or `IServer` for either transport. |
| `ITcpConnection c = new PipeConnection()` | Use `IPipeConnection`, or `IConnection` for either transport. |
| `PipeServer.StartAsync(int)`, `PipeConnection.ConnectAsync(host, port)` | Removed; they only existed to satisfy the TCP interfaces. Pass a pipe name. |
| Your own class implements an HRpc interface, or you mock one by hand | The interfaces now include requests, push, cancellation tokens and, on .NET 8+, `IAsyncDisposable`. Add the missing members. |
| Passing `SendAsync` or `BroadcastAsync` as a delegate | They have an optional `CancellationToken` now. Wrap the call in a lambda. |

`TcpClientWrapper`, `PipeClientWrapper`, `ITcpClient` and `IPipeClient` still work but give an
obsolete warning, and will be removed in 3.0. Use `Connection`, or `TcpConnection` and
`PipeConnection` directly.

## Target frameworks

The package contains `net48`, `net8.0` and `net10.0` builds. The `net9.0` build is gone because
.NET 9 is out of support; .NET 9 apps get the `net8.0` build automatically.
