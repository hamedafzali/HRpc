# HRpc Roadmap

Where HRpc is heading, and why. This is a plan, not a promise: priorities can change, and
nothing here ships until it appears in [`CHANGELOG.md`](../CHANGELOG.md).

_Last reviewed: 2026-12-24, against 1.4.1._

## Where HRpc fits

There are mature options for .NET inter-process communication. HRpc should not try to beat
them at their own game. It should be the best choice in its own niche.

| Option | Strengths | Costs | Pick it when |
|--------|-----------|-------|--------------|
| **gRPC** over UDS / named pipes ([built into ASP.NET Core, .NET 8+](https://learn.microsoft.com/aspnet/core/grpc/interprocess)) | Contracts, codegen, streaming, every language | `.proto` files, codegen, ASP.NET Core host, no `net48` server | Large systems with a strict schema |
| **[StreamJsonRpc](https://github.com/microsoft/vs-streamjsonrpc)** (JSON-RPC 2.0) | Standard protocol, method proxies, cancellation, MessagePack | Method-call model, more concepts to learn | Calling methods on another process |
| **[H.Pipes](https://github.com/HavenDV/H.Pipes)** | Typed messages, multi-client pipe server | Named pipes only. Defaults to `BinaryFormatter`. | Windows desktop, .NET on both ends |
| **HRpc** | Events and request/response, one dependency-free package, `net48` to `net10`, a wire format any language can speak in about 20 lines | Smaller feature set, younger ecosystem | Simple messaging between local processes, including non-.NET ones |

**HRpc's niche:** the simplest way to connect a .NET process to anything else (another .NET
app, a Python script, an Electron/Tauri UI, an AI agent) with plain newline-delimited JSON.
The plan below works in this order:

1. **Be dependable.** Fix the known defects before adding features (1.4.2).
2. **Be safe by default** and run as a sidecar: bind address, send timeouts, stdio, AOT (1.5).
3. **Speak to everything.** A language-neutral protocol spec plus small reference clients (1.6).
4. **Grow on demand.** WebSocket, TLS and the MCP bridge wait for someone to ask for them.

## Shipped

| Version | What |
|---------|------|
| 1.2.0 | Typed JSON payloads (protocol v2), named-pipe transport, recoverable parse errors, max message size, `net48`/`net8.0`/`net9.0`. |
| 1.3.0 | Correlated request/response: `OnRequest` on servers, `SendAndWaitAsync` on connections. |
| 1.3.1 | Writes serialized per connection (fixes frame corruption under concurrent sends). `Logger` marked `[Obsolete]`. CI on Node 24 actions. |
| 1.3.2 | `net10.0` target, ahead of .NET 8/9 end of support on 2026-11-10. CI on Linux **and macOS** for every modern target. |
| 1.4.0 | Server push (`SendAsync`/`BroadcastAsync`, client ids), request cancellation with a `RequestContext` token, `MaxConcurrentRequests`, late replies dropped, TCP `KeepAlive`, `CurrentUserOnly` pipes, a shared internal transport core, and a fix for the `PipeServer` idle CPU/memory leak. Wire-compatible with 1.3 in both directions, tested against the released 1.3.2 binary. |
| 1.4.1 | `HRpc.dll` carries the package version instead of 0.0.0.0. |

## 1.4.2: reliability fixes (next)

**Status: implemented, not yet released.**

Bug fixes only: no new API and no wire change. Each was reproduced against 1.4.1 on
2026-12-24 (macOS, `net10.0`). Each fix needs a regression test.

| # | Defect | Fix |
|---|--------|-----|
| 1 | **`Server.Dispose()` does not stop the server.** On both TCP and pipes it drops the reference while the listener keeps accepting clients and running handlers. `PipeServer.Dispose()` only clears a flag, and `TcpServer` is not disposable. Changing `TransportType` or calling `StartAsync` twice leaks a server the same way. | `Dispose()` cancels the server and closes its listener and clients without blocking on handlers. |
| 2 | **One failed accept stops a `TcpServer` for good.** A transient error, such as running out of file descriptors, ends the accept loop. Later clients connect at the OS level but are never served. | Report the error, pause briefly and keep accepting. `PipeServer` had the same problem when creating a pipe instance failed. |
| 3 | **The `SendAndWaitAsync` timeout does not cover sending.** The clock starts after the write, so a peer that stops reading blocks the call indefinitely. The cancellation token is ignored during that time too. | Start the clock before the write. On timeout, stop waiting but let the write finish: aborting it part-way would corrupt the framing. |
| 4 | **A request with `"eventName": null` drops the client.** The handler lookup throws outside the recoverable path. | Treat it as a malformed message: raise `ErrorOccurred`, skip it, keep the connection. |
| 5 | **`PipeServer.StartAsync` succeeds when the pipe cannot be created**, for example when the name is too long. The error only reaches `ErrorOccurred`. | Create the first pipe instance before returning, so the call throws like TCP does for a port in use. |

Housekeeping in the same release:

- `PROTOCOL.md` still says there is no server push and that it is planned for 1.4.0. Correct it.
- Document the real pipe socket path and the absolute-path option (see
  [Cross-platform notes](#cross-platform-notes)).
- Remove the "RESERVED for v1.3.0" wording from the `MessageEnvelope` XML docs.
- Add a `LICENSE` file. The package declares MIT but the repository has no license text.
- Add a README note that building needs the .NET 10 SDK or newer.

## 1.5.0: safe defaults and sidecars

| Item | Why | Notes |
|------|-----|-------|
| **`BindAddress` for TCP servers** | A TCP server listens on every network interface, there is no authentication, and there is no way to restrict it. | A property on `TcpServer` and `Server`. The default stays "all interfaces" for compatibility, and every sample sets loopback. The default changes in 2.0. |
| **`SendTimeout` and cancellable sends** | One client that stops reading blocks `BroadcastAsync` for its caller indefinitely. | A timed-out write leaves a partial line, so the server must drop that client. Add `CancellationToken` overloads to `SendAsync` and `BroadcastAsync`. |
| **Fast failure for unknown requests** | Calling an event name with no handler waits for the full timeout. | Reply `errorResponse` with code `NoHandler` when there is no handler **and** no `MessageReceived` subscriber. Otherwise keep the current fall-through. |
| **`IAsyncDisposable`** on servers and connections | `await using` gives a clean, awaited shutdown. | `net8.0+` only; `net48` keeps `StopAsync`. |
| **Stdio transport** | Talk to a child process with no ports, pipe names or firewall prompts. The easiest way for an Electron/Tauri app or a script to run a .NET helper. | One peer per process. `MessageSession` already works on any `Stream`; it needs separate read and write streams. Anything else that writes to stdout corrupts the stream, so document sending logs to stderr. |
| **Native AOT and trimming** | Sidecars and CLI tools are the main AOT users. | An AOT-analyzer build reports `IL2026`, `IL3050` and `IL2090` warnings. Use a source-generated context for the envelope, add `JsonTypeInfo<T>` payload overloads, and publish an AOT smoke test in CI. |
| **Target frameworks** | .NET 8 and 9 both reached end of support on 2026-11-10, and .NET 11 is out. | Drop the `net9.0` build; .NET 9 apps use the `net8.0` one. Keep `net8.0` as the floor. Run the tests on .NET 11 without adding a target. |

Also test `net8.0+` on Windows in CI. Today only `net48` runs there, so the modern build's
Windows pipe code has no coverage.

## 1.6.0: cross-language support

This is what sets HRpc apart from the alternatives, so it comes before more transports.

1. **A language-neutral protocol spec.** Split the wire rules out of
   [`PROTOCOL.md`](PROTOCOL.md), which also covers .NET API behavior, into a short spec:
   framing, envelope fields, request/response, cancel, errors. Define half-close: today a
   client that sends a request and then shuts down its sending side has that request cancelled.
2. **Conformance test vectors.** Example messages and expected handling (valid, malformed,
   oversized, null and unknown fields) that every implementation, including the .NET one, runs.
3. **Reference clients** for **Python** first, then **TypeScript/Node**. Each is a few hundred
   lines, kept in this repo and tested in CI against the .NET server over TCP and Unix sockets.

## 1.7.0: streaming responses

A request can get several response chunks under one `cid`, read on the caller's side as an
`IAsyncEnumerable`. Useful for progress, large results and LLM token streams. It is negotiated
through `caps` like cancellation, and builds on it: stopping the enumeration cancels the request.
Settle flow control before the wire format, because a slow reader must not block other replies on
the same connection.

## On demand

Designed but not scheduled. Each starts when a real user needs it.

| Item | Notes |
|------|-------|
| **`HRpc.Mcp` bridge** | Exposes `OnRequest` handlers as [Model Context Protocol](https://modelcontextprotocol.io) tools, using the official [C# SDK](https://csharp.sdk.modelcontextprotocol.io/) (stable, now at 2.x). Start with a sample in `SAMPLES.md`; make it a package only if the sample gets used. |
| **WebSocket transport** | The only option in browsers. A server on `HttpListener` cannot do TLS on Linux or macOS, so it would need a reverse proxy or an ASP.NET Core package. |
| **TLS for TCP** | `SslStream` around the existing stream. Only useful together with authentication. |
| **Token authentication** | A shared-secret handshake for TCP. Needed before HRpc can be recommended across machines. |
| **Auto-reconnect** | [`SAMPLES.md`](SAMPLES.md) has a working loop. Build it in only if people keep copying it. |
| **Heartbeat** | A ping/pong envelope for pipes and half-open proxies, which TCP `KeepAlive` does not cover. |
| **In-memory transport** | For tests. Tests on unique pipe names work well today. |

## 2.0: breaking cleanup (only when there's enough to justify it)

- Remove `Utils.Logger` (obsolete since 1.3.1).
- Fix interface naming: `ITcpServer` is used for pipes too, and `IPipeConnection` inherits
  `ITcpConnection`.
- Add the 1.3 to 1.7 methods (`SendAndWaitAsync`, `OnRequest`, push) to the interfaces.
- Make pipes `CurrentUserOnly` and TCP servers loopback-only by default (secure by default).
- Re-evaluate `net48` + Newtonsoft versus `netstandard2.0` + System.Text.Json. One serializer
  everywhere would remove a whole class of behavior differences between `net48` and `net8.0+`.
  It could also make HRpc usable from Unity (see below).

## Cross-platform notes

How HRpc behaves on each platform today, and what the plan changes.

| Platform | TCP | Named pipes | Notes / plan |
|----------|-----|-------------|--------------|
| **Windows** (`net48`, `net8+`) | ✅ | ✅ Native Windows pipes | `net48` tested in CI. `net8+` is only tested on Linux/macOS until 1.5. |
| **Linux** (`net8+`) | ✅ | ✅ Emulated (see below) | Tested in CI. |
| **macOS** (`net8+`) | ✅ | ✅ Emulated, short-path caveat | Tested in CI since 1.3.2. |
| **Browser / Blazor WASM** | ❌ No raw sockets | ❌ | Needs the WebSocket transport (on demand). |
| **Android / iOS (MAUI)** | ✅ Probably | Not useful | Untested. TCP to a desktop or server is the realistic use. |
| **Unity** | Untested | Untested | IL2CPP builds have reported `NamedPipeServerStream` failures. Revisit with the 2.0 `netstandard2.0` question. |
| **Non-.NET peers** | ✅ | ⚠️ See below | Any language can speak the wire format today, including over Unix sockets. Reference clients make it first-class (1.6). |

**Named pipes outside Windows.** On Linux and macOS, .NET implements
`NamedPipeServerStream`/`NamedPipeClientStream` on top of Unix domain sockets. Consequences:

- **A plain name** such as `my-pipe` becomes a socket at `<temp dir>/CoreFxPipe_my-pipe`. The
  temp directory is `$TMPDIR` if set, otherwise `/tmp/`. On macOS it is a long per-user path
  under `/var/folders/`.
- **An absolute path** such as `/tmp/my-app.sock` is used exactly as given. This is the best
  choice when the other side is not .NET, and it works today with no new transport: a Python
  `AF_UNIX` client called a 1.4.1 server this way on macOS. It is not portable to Windows.
- The socket is not a FIFO (`mkfifo`) and not a Windows-style `\\.\pipe\` path.
- macOS limits the full socket path to 104 characters, including the temp directory, so keep
  pipe names short or use an absolute path.
- `PipeSecurity` ACLs are Windows-only. On Unix, access is controlled by the socket file's
  permissions, which is another reason for the `CurrentUserOnly` option.
- Pipes are same-machine only on every OS. HRpc does not support remote Windows pipes over
  SMB, by design. Use TCP behind a trusted tunnel across machines.

## Considered, not planned

| Idea | Why not |
|------|---------|
| **Embedding an LLM client** | Calling a model is the application's job. HRpc carries the messages; `HRpc.Mcp` covers the AI-tool use case. |
| **Full JSON-RPC 2.0 compatibility mode** | StreamJsonRpc already does this well. HRpc's value is its simpler event-plus-request model. |
| **MessagePack / binary payloads** | Would break "any language in 20 lines". Revisit only with measured demand. |
| **Remote Windows named pipes (SMB)** | Windows-only and firewall-hostile. TCP through a tunnel covers it. |
| **Service discovery / message broker** | Out of scope. Use a real broker (RabbitMQ, NATS, Redis) for many-to-many messaging. |

## Known gaps (not yet scheduled)

- **Authentication and encryption on TCP.** None. Until `BindAddress` ships in 1.5, a TCP server
  is reachable from the network unless a firewall blocks it. Use pipes with `CurrentUserOnly`
  for same-machine messaging, and a trusted tunnel across machines.
- **Replay protection.** None, and none planned at the library level.
