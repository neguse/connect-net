# connect-net Design

connect-net is a native C# implementation of the [Connect RPC protocol](https://connectrpc.com/docs/protocol).
It provides a Unity-compatible client (.NET Standard 2.1), an ASP.NET Core server (.NET 10+), and a protoc
plugin for code generation.

It exists to solve the difficulty of using gRPC from Unity (no native HTTP/2 support): the Connect protocol
works over plain HTTP/1.1, enabling type-safe RPC from Unity.

See the [README](../README.md) for usage and features. This document covers internal design and design decisions.

## Design decisions

### Native implementation instead of wrapping gRPC-generated code

We considered transparently wrapping gRPC-generated code and translating to the Connect protocol, the way
grpc-dotnet supports gRPC-Web, and rejected it. gRPC-Web and gRPC share nearly the same wire format, but
Connect and gRPC differ fundamentally:

- Unary: Connect uses no envelope; gRPC requires the 5-byte envelope
- Stream end: Connect uses flag 0x02 + JSON; gRPC uses flag 0x80 + MIME headers
- Errors: Connect uses a JSON body + HTTP status code; gRPC uses trailers only, always HTTP 200

These differences turn a "transparent layer" into a protocol bridge at least as complex as a native
implementation. Every other Connect RPC implementation (Swift, Kotlin, ...) made the same call: native
implementation plus a dedicated protoc plugin.

### protoc plugin written in Go

`tools/protoc-gen-connect-csharp` is written in Go — the same choice as connect-swift and connect-kotlin,
because Go's protobuf library is best suited to driving the plugin API.

## Project layout

| Project | Contents |
|---|---|
| `src/ConnectNet` | Protocol core: `ICodec` (`ProtobufCodec` / `JsonCodec`), `ICompressor` (gzip / deflate), envelope framing (`Envelope` / `EnvelopeFrame`), WebSocket message framing (`ConnectWebSocket`), error types (`ConnectException` / `ConnectCode`), interceptor abstractions, buffer pooling (`Pooling/`) |
| `src/ConnectNet.Client` | `ConnectChannel` (HTTP handling for all RPC kinds), `CallOptions`, `ClientStreamCall` / `BidiStreamCall`, the handlers for Unity (`UnityWebRequestHandler`, and `WebGLFetchHandler` with `WebGLFetch.cs` and `WebGLFetch.jslib` for a WebGL player) |
| `src/ConnectNet.Server` | ASP.NET Core integration: service registration and routing, per-RPC-kind handlers, the WebSocket handshake and call, health checks, server reflection |
| `src/ConnectNet.Validation` | protovalidate implementation (see [validation-design.md](validation-design.md)) |
| `tools/protoc-gen-connect-csharp` | Service stub code generation plugin (Go) |

Dependency direction: `ConnectNet.Client` / `ConnectNet.Server` → `ConnectNet`. `ConnectNet` depends on Google.Protobuf, System.Text.Json and System.IO.Pipelines; `ConnectNet.Client` adds Microsoft.Bcl.AsyncInterfaces.
The client side stays on .NET Standard 2.1 for Unity compatibility; only the server side depends on ASP.NET Core.

## Code generation

Two protoc plugins run side by side:

- `protoc-gen-csharp` (official) → message types
- `protoc-gen-connect-csharp` (this project) → service stubs (`.connect.cs`)
- `protoc-gen-connect-csharp` (this project) → proto-JSON readers and writers (`.connect-json.cs`), which `JsonCodec` uses instead of `JsonFormatter` / `JsonParser`

Generated code must compile in Unity, which means C# 9 and no `ConnectNet.Server`. `tests/ConnectNet.Unity.CompileCheck` pins this on every build.

The generated code for each service has four parts:

- `{Service}Methods` — service name and method path constants
- `I{Service}Client` / `{Service}Client` — client; a thin layer delegating to the matching `ConnectChannel` method
- `{Service}Base` — server base class; unimplemented methods throw `ConnectCode.Unimplemented`
- `{Service}Definition` — `IConnectServiceDefinition` implementation holding one `ConnectMethodDescriptor`
  per method (parser, RPC kind, handler delegate, GET eligibility) plus the `FileDescriptor`, consumed by
  server routing and reflection

## Wire format

Follows the [Connect protocol specification](https://connectrpc.com/docs/protocol). Key points:

- Unary bodies are raw bytes with no envelope; errors are an HTTP status code plus a JSON body
- Streaming frames messages with a 5-byte envelope (1 flag byte + big-endian uint32 length).
  Flags: 0x01 = compressed, 0x02 = EndStream (JSON carrying trailers / error)
- Content-Type is `application/{codec}` for unary and `application/connect+{codec}` for streaming

### WebSocket streaming

Client streaming and bidi streaming can also travel over a WebSocket, for clients that cannot stream a
request body. The handshake is an HTTP/1.1 upgrade of the procedure's own path, and the subprotocol
`connectrpc.1+{codec}` selects the codec. One connection carries one RPC.

- Each WebSocket message is a one-byte marker followed by its payload, which replaces the envelope:
  `M` metadata (a JSON array of `[key, value, ...]` arrays), `B` one message, `C` the end of the
  client's messages, `S` the end of the stream (the same JSON as the EndStream envelope)
- `M`, `C` and `S` are text frames; `B` is a text frame for JSON and a binary frame otherwise
- Each side sends `M` first. Request headers and the timeout cannot be handshake headers, because a
  browser cannot set those: the headers go in the client's `M`, the timeout in the
  `connect-timeout-ms` query parameter
- There is no message-level compression

`ConnectWebSocket` in `src/ConnectNet` holds what both sides share: markers, frame-type rules, and the
metadata encoding with its validation.

## Client architecture

`ConnectChannel.ForAddress(uri, options)` is the single entry point. `ConnectChannelOptions` accepts an
`HttpClient` or `HttpMessageHandler`:

- When omitted, the channel builds an HttpClient with conservative defaults (redirects, cookies, and
  automatic decompression disabled)
- Inject YetAnotherHttpHandler (Unity HTTP/2), `WebGLFetchHandler` (a Unity WebGL player),
  `UnityWebRequestHandler` (wherever Unity runs), DelegatingHandler chains
  (Polly / OpenTelemetry), or test mocks as the handler

Streaming opens the response stream immediately via `HttpCompletionOption.ResponseHeadersRead` and exposes
it as `IAsyncEnumerable<T>` (server streaming) or `ClientStreamCall` / `BidiStreamCall` (with a send side).

`UnityWebRequestHandler` keeps the same contract on top of `UnityWebRequest`: it hands the response over
when its body starts to arrive, and the channel reads the body while it arrives. `MaxResponseBytes`
therefore applies before the rest of a response is received, and a server stream yields each message when
it is sent. `UnityWebRequest` has no way to slow a server down, so the handler holds what has arrived and
has not been read, up to `MaxBufferedBytes`, and fails a response that gets further ahead of its reader
than that; a reader that leaves aborts the request. Every use of `UnityWebRequest` is on Unity's main
thread, and the body arrives decoded, so `Content-Encoding` and `Content-Length` are not handed over. A
WebGL player has no timer that fires, so there the handler gives a call's deadline, read from
`Connect-Timeout-Ms`, to `UnityWebRequest` as its timeout. The handler is compiled only in Unity.
`tests/ConnectNet.Unity.StandIn` compiles it as Unity does, against stand-ins for the UnityEngine types it
uses, so that the unit tests can play the engine's main loop and the network.

`WebGLFetchHandler` keeps the contract in a WebGL player through the browser's `fetch`, which
`WebGLFetch.jslib` offers to the player and `WebGLFetch.cs` declares. It hands the response over when its
headers arrive and asks the browser for the next part of the body only once the body is read and while it
holds less than 1 MiB of it unread, so the browser holds back a server that sends faster than the player
reads, and nothing of a response stays in the page after it was read. The browser's timer ends a request at the call's deadline, and the handler
reports that as a timeout, which the call takes for its deadline whatever its own clock says. A redirect
fails the request. A WebGL player has one thread: nothing here waits or locks.
`tests/ConnectNet.Unity.WebGLStandIn` compiles the handler as a WebGL player does, with a stand-in for
`WebGLFetch` that the unit tests answer as the browser.

Deadlines are not only propagated to the server via `Connect-Timeout-Ms` but also enforced locally on the
client; expiry is classified as `ConnectCode.DeadlineExceeded` even when racing a caller-side cancel.
A deadline counts from the moment the call is made, and the request of a call may be made later: what it
states is the time the call has left then, rounded up to the millisecond, and a call with no time left
makes no request.
When the deadline passes or the caller cancels, the client also disposes the response, so a read of the
body that is waiting ends then even on a handler that does not end it for its token, as the default handler
of a Unity IL2CPP player does not. A call that has been canceled or is past its deadline ends as `Canceled`
or `DeadlineExceeded`, whatever its last operation reports: a failed read, the end of the body, or a
handler's own timeout. The deadline is read off the clock as well as the timer, because no timer fires on
Unity WebGL.

`ClientStreamCall` and `BidiStreamCall` are abstract: the channel returns the HTTP implementation
(`HttpClientStreamCall` / `HttpBidiStreamCall`) or, with `ConnectChannelOptions.WebSocket.Enabled`, the
WebSocket one. Both WebSocket calls are thin faces of `WebSocketCall`, which is one RPC on one
`ClientWebSocket`. A single task connects, sends the request headers in `M`, and then owns every read of
the connection, handing response messages to the caller through `ResponseQueue`, which holds one message
until it is read. The RPC ends exactly once, with the first of the server's `S`, a protocol error, the
loss of the connection, the deadline, or cancellation; whatever ends it also sends the Close frame
(1000 after `S` and for cancellation, 3102 for an error on the client's side) and then keeps reading
until the server's, so that closing the connection cannot reset it over unread data and destroy that
frame.

The client is built for .NET Standard 2.1 and for .NET 8, and the two differ in one place, the WebSocket
handshake (`WebSocketHandshake`). On .NET, `ClientWebSocket` sends the handshake through a handler of its
own that follows redirects and discards the response of a refused handshake, with no option for either, so
the library gives it a handler that does neither. .NET Standard 2.1 has no way to do that; Unity's
`ClientWebSocket` performs the handshake itself, does not follow redirects, and reports a refused handshake
without its status. A .NET runtime older than 8 runs the .NET Standard build and keeps the behavior of its
own `ClientWebSocket`: it follows a redirect, and the request headers in `M` go to the host the redirect
names.

## Server architecture

Endpoint routing via `AddConnectServices()` + `MapConnectService<TImpl>({Service}Definition.Instance)`.
The definition's `ConnectMethodDescriptor` list is enumerated and each method is routed to the handler for
its RPC kind (`ConnectUnaryHandler` / `ConnectServerStreamHandler` / `ConnectClientStreamHandler` /
`ConnectBidiStreamHandler`).

Protocol concerns shared across handlers — strict content-type parsing, Accept-Encoding negotiation with
q-values, bounded timeout handling — live in `ConnectServerProtocol`. Each handler validates the request,
deserializes, builds a `ConnectContext`, invokes the service, and writes the response, converting
`ConnectException` into an HTTP status + JSON (unary) or an EndStream frame (streaming).

With `ConnectServerOptions.WebSocket.Enabled`, every procedure also takes GET requests that are WebSocket
handshakes; a unary or server streaming procedure accepts the upgrade only to refuse the RPC in-band,
which is the one place a browser can read the reason. `ConnectWebSocketHandler` refuses what concerns the
connection (subprotocol, origin) with an HTTP status before the upgrade, and `ConnectWebSocketServerCall`
runs the RPC. The handshake endpoint runs behind its own `UseWebSockets()` pipeline, so the application
does not add the middleware.

The call has one receive loop that owns every read of the connection. It checks each message against the
request state (awaiting `M`, open, ended by `C`), decodes `B` messages into a bounded channel that the
service method reads, and keeps reading after `C` and after `S`: a Close frame before `S` is how a client
cancels, and reading until the client's Close frame is what keeps a connection reset from destroying `S`.
A failure of the stream itself (a protocol error, an oversized message) is recorded once and outranks
whatever the service method returns. The call always ends the same way: `M` if not yet sent, `S` with
the outcome, a Close frame, then the wait for the client's.

Health checks (`MapConnectHealthCheck`) are grpc.health.v1-compatible; server reflection
(`MapConnectReflection`) serves standard gRPC Server Reflection over the Connect protocol, answering from
the `FileDescriptor` held by each definition.

## Error handling

`ConnectException` carries one of the 16 Connect error codes (`ConnectCode`) and `ConnectErrorDetail`
entries (protobuf Any).

- Client: non-200 / EndStream errors are JSON-parsed and thrown; transport exceptions are wrapped with the
  cause preserved
- Server: `ConnectException` maps to the code's HTTP status + JSON; unexpected exceptions become `Internal`

## Performance

Hot paths (serialization, compression, enveloping, HTTP bodies) avoid intermediate `byte[]` allocations via
`Pooling/ArrayPoolBufferWriter` and `PooledMemoryHttpContent`. Writing through the codec layer does not
allocate, and reading allocates the decoded message; what remains is HttpClient / ASP.NET Core
framework-internal allocation. We accept that
rather than dropping to a custom transport, which would forfeit compatibility with `IHttpClientFactory`,
Polly, and OpenTelemetry instrumentation.

`JsonCodec` reads and writes UTF-8 directly through the generated `.connect-json.cs` code. Messages without it, and the shapes the generator leaves out (well-known types inside repeated or map fields, `NullValue`), go through Google.Protobuf's string-based `JsonParser` / `JsonFormatter`, which is the slower path.

Response compression is opt-in through `ConnectServerOptions.CompressMinBytes`: it spends CPU on every message whether or not the data shrinks, and only the application knows its payloads.

## Testing

| Project | Contents |
|---|---|
| `tests/ConnectNet.Tests` | Unit tests (including in-process HTTP via `TestServer`) |
| `tests/ConnectNet.IntegrationTests` | Interop tests against the connect-go implementation |
| `tests/ConnectNet.Conformance` | Harness for the official [connectrpc/conformance](https://github.com/connectrpc/conformance) suite (client and server modes; 100% pass is maintained) |
| `tests/ConnectNet.Cel.Conformance` | The CEL engine against the pinned cel-spec corpus |
| `tests/ConnectNet.Protovalidate.Conformance` | The validator against the pinned Protovalidate suite |
| `tests/ConnectNet.Validation.Smoke` | Consumes the packed `ConnectNet.Validation` package from a separate application |
| `tests/ConnectNet.Unity.CompileCheck` | Compiles the client's generated code under Unity's constraints, and `WebGLFetch.cs` as a WebGL player does |
| `tests/ConnectNet.Unity.StandIn` | Compiles `UnityWebRequestHandler` under Unity's constraints, against stand-ins for UnityEngine that the unit tests drive |
| `tests/ConnectNet.Unity.WebGLStandIn` | Compiles both Unity handlers as a WebGL player does, `WebGLFetchHandler` against a stand-in for the browser that the unit tests drive |
| `tests/ConnectNet.Benchmarks` | Allocation measurements with BenchmarkDotNet |

The conformance run procedure (fetching connectconformance, `config.yaml`, launch commands) is kept in
executable form in `.github/workflows/ci.yml`; the same steps work locally.
