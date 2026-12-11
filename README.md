# connect-net

A C# implementation of the [Connect protocol](https://connectrpc.com/docs/protocol) for .NET.

Build type-safe RPC clients and servers that work over HTTP/1.1 and HTTP/2.

## Features

- **Unity compatible** — Client library targets .NET Standard 2.1
- **Full RPC support** — Unary, Server Streaming, Client Streaming, Bidirectional Streaming
- **WebSocket streaming** — Client and bidi streaming for clients without HTTP/2
- **Multiple codecs** — Protobuf and JSON
- **gzip/deflate compression** — Request and opt-in response compression with negotiation
- **Interceptors** — Client-side middleware for unary RPCs, server-side middleware for unary and streaming RPCs
- **GET requests** — Cache-friendly idempotent RPCs via query parameters
- **Health checks** — gRPC-compatible health endpoint (`grpc.health.v1.Health/Check`)
- **Service discovery** — Server reflection via `/connect/v1/services` and gRPC reflection
- **Code generation** — `protoc-gen-connect-csharp` plugin generates typed clients and server stubs

## Quick Start

### Define your service

```protobuf
syntax = "proto3";
package example;
option csharp_namespace = "Example";

service GreeterService {
  rpc SayHello (HelloRequest) returns (HelloResponse);
  rpc SayHelloStream (HelloRequest) returns (stream HelloResponse);
  rpc CollectHellos (stream HelloRequest) returns (HelloResponse);
  rpc Chat (stream HelloRequest) returns (stream HelloResponse);
}

message HelloRequest { string name = 1; }
message HelloResponse { string message = 1; }
```

### Generate code

```bash
protoc --csharp_out=. --connect-csharp_out=. greeter.proto
```

This generates three files:
- `Greeter.cs` — Protobuf message classes (from `--csharp_out`)
- `GreeterService.connect.cs` — Connect RPC client, server base class, and service definition (from `--connect-csharp_out`)
- `greeter.connect-json.cs` — proto-JSON code that `JsonCodec` uses for these messages (from `--connect-csharp_out`)

### Server

```csharp
using ConnectNet;
using ConnectNet.Server;

// Implement the generated base class
public class GreeterImpl : GreeterServiceBase
{
    public override Task<HelloResponse> SayHello(HelloRequest request, ConnectContext context)
    {
        return Task.FromResult(new HelloResponse { Message = $"Hello {request.Name}!" });
    }
}

// Register in ASP.NET Core
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddConnectServices();
builder.Services.AddSingleton<GreeterImpl>();

var app = builder.Build();
app.MapConnectService<GreeterImpl>(GreeterServiceDefinition.Instance);
app.Run();
```

### Client

```csharp
using ConnectNet.Client;

var channel = ConnectChannel.ForAddress("https://localhost:5000");
var client = new GreeterServiceClient(channel);

var response = await client.SayHelloAsync(new HelloRequest { Name = "World" });
Console.WriteLine(response.Message); // Hello World!
```

### Client (Unity)

The steps below were run on Unity 6000.3 with the Mono and IL2CPP scripting backends on Linux, and on WebGL.

1. Build the client and its dependencies, then copy every DLL into `Assets/Plugins`:

   ```bash
   dotnet publish src/ConnectNet.Client -c Release -f netstandard2.1 -o out
   ```

2. Generate the code and copy all three files into `Assets`. `<Service>Definition` is the server's and is compiled out in Unity.

   ```bash
   protoc --csharp_out=. --connect-csharp_out=. greeter.proto
   ```

3. Call the service:

```csharp
// HTTP/1.1 (default): works with Unity's built-in HTTP stack
// Supports: Unary, Server Streaming
var channel = ConnectChannel.ForAddress("https://api.example.com");
var client = new GreeterServiceClient(channel);
var response = await client.SayHelloAsync(new HelloRequest { Name = "Unity" });
```

Client Streaming and Bidirectional Streaming need either WebSocket streaming or HTTP/2.

#### WebSocket streaming

With [WebSocket streaming](#websocket-streaming), Client Streaming and Bidirectional Streaming work over HTTP/1.1 with what Unity ships: no native library. The server must enable it.

```csharp
// HTTP/1.1 + WebSocket: enables all RPC types
var options = new ConnectChannelOptions();
options.WebSocket.Enabled = true;
var channel = ConnectChannel.ForAddress("https://api.example.com", options);
var client = new GreeterServiceClient(channel);
```

This was run on Unity 6000.3 with the Mono and IL2CPP scripting backends on Linux. It is not available on WebGL, which has no `ClientWebSocket`.

#### HTTP/2 with YetAnotherHttpHandler

[YetAnotherHttpHandler](https://github.com/Cysharp/YetAnotherHttpHandler) (YAHA) is an HTTP/2 transport, which also carries Client Streaming and Bidirectional Streaming:

```csharp
// HTTP/2: enables all RPC types including Client/Bidi Streaming
using Cysharp.Net.Http;

var handler = new YetAnotherHttpHandler { Http2Only = true };
var channel = ConnectChannel.ForAddress("https://api.example.com", new ConnectChannelOptions { HttpHandler = handler });
var client = new GreeterServiceClient(channel);
```

Install YAHA by following its [documentation](https://github.com/Cysharp/YetAnotherHttpHandler). It ships native libraries for the platforms it supports.

#### Unity WebGL

Unity WebGL builds cannot use `SocketsHttpHandler`. In a WebGL player use `WebGLFetchHandler`, which sends through the browser's `fetch`. It is not in `ConnectNet.Client.dll`: copy `src/ConnectNet.Client/WebGLFetchHandler.cs` and `WebGLFetch.cs` into `Assets`, and `WebGLFetch.jslib` into `Assets/Plugins`.

```csharp
var channel = ConnectChannel.ForAddress("https://api.example.com", new ConnectChannelOptions { HttpHandler = new WebGLFetchHandler() });
var client = new GreeterServiceClient(channel);
```

`WebGLFetchHandler` runs in a WebGL player only. In the Editor and in other players use another handler, such as `UnityWebRequestHandler` below:

```csharp
HttpMessageHandler handler = Application.platform == RuntimePlatform.WebGLPlayer
    ? new WebGLFetchHandler()
    : new UnityWebRequestHandler();
```

A response is handed over when its headers arrive, and its body is taken from the browser as it is read: `MaxResponseBytes` refuses an oversized response before the rest of it is received, and a Server Streaming call yields each message when the server sends it. The browser holds back what is not read yet, so a server that sends faster than the player reads is slowed down, and nothing of a response stays in the page after it was read.

The browser decodes a response in the codings it asked for, and the handler leaves `Content-Encoding` out of the response it hands over. A compressor of your own therefore does not apply to Unary responses through this handler.

A redirect is not followed and fails the call. The browser attaches the cookies of the page's own origin to a call that goes there, and none to a call that goes to another origin.

A Client Streaming call goes as it does over HTTP elsewhere: its messages are held in memory until `CloseAndReceiveAsync`, and leave as one request. Bidirectional Streaming is not available on WebGL: a request is sent whole before any of its response is handed over, and the client's WebSocket streaming does not run there.

#### UnityWebRequestHandler

`UnityWebRequestHandler` is backed by `UnityWebRequest` and runs wherever Unity does. It depends on `UnityEngine`, so it is not in `ConnectNet.Client.dll`: copy `src/ConnectNet.Client/UnityWebRequestHandler.cs` into `Assets`.

```csharp
var channel = ConnectChannel.ForAddress("https://api.example.com", new ConnectChannelOptions { HttpHandler = new UnityWebRequestHandler() });
```

A response is read while it arrives: `MaxResponseBytes` refuses an oversized response before the rest of it is received, and a Server Streaming call yields each message when the server sends it.

`UnityWebRequest` cannot slow a server down. What has arrived and has not been read yet is held in memory, up to `UnityWebRequestHandler.MaxBufferedBytes` (16 MiB by default); a response that gets further ahead of its reader fails with `ConnectCode.ResourceExhausted`. Keep the bound at or above the channel's `MaxResponseBytes`.

The body reaches the channel decoded, and the handler leaves `Content-Encoding` out of the response it hands over. Outside WebGL, `UnityWebRequest` decodes `gzip` and `deflate` itself and fails a response with any other `Content-Encoding`; in a WebGL player the browser decodes the codings it asked for. A compressor of your own therefore does not apply to Unary responses through this handler.

A request is sent whole, so a Bidirectional Streaming call gets no response before it has closed its request.

In a WebGL player this handler works within what `UnityWebRequest` gives it there, which is why `WebGLFetchHandler` exists. Unity keeps the bytes of a response in the page until the response ends, whoever has read them, so a Server Streaming call that stays open grows the page's memory by everything it has received. A stream that outruns its reader by more than `MaxBufferedBytes` fails. And a deadline is rounded up to the next second.

## Streaming

### Server Streaming

The server sends multiple responses for a single request. The client receives an `IAsyncEnumerable<TResponse>`.

```csharp
// Server
public override async IAsyncEnumerable<HelloResponse> SayHelloStream(
    HelloRequest request,
    ConnectContext context,
    [EnumeratorCancellation] CancellationToken ct = default)
{
    for (int i = 0; i < 5; i++)
    {
        yield return new HelloResponse { Message = $"Hello {request.Name} #{i}" };
        await Task.Delay(100, ct);
    }
}

// Client
await foreach (var response in client.SayHelloStreamAsync(new HelloRequest { Name = "World" }))
{
    Console.WriteLine(response.Message);
}
```

### Client Streaming

The client sends multiple requests and receives a single response. Uses `ClientStreamCall<TReq, TRes>`.

```csharp
// Server
public override async Task<HelloResponse> CollectHellos(
    IAsyncEnumerable<HelloRequest> requests,
    ConnectContext context)
{
    var names = new List<string>();
    await foreach (var request in requests)
    {
        names.Add(request.Name);
    }
    return new HelloResponse { Message = $"Hello {string.Join(", ", names)}!" };
}

// Client
using var call = client.CollectHellosAsync();
await call.SendAsync(new HelloRequest { Name = "Alice" });
await call.SendAsync(new HelloRequest { Name = "Bob" });
var response = await call.CloseAndReceiveAsync();
Console.WriteLine(response.Message); // Hello Alice, Bob!
```

### Bidirectional Streaming

Both client and server stream messages. Uses `BidiStreamCall<TReq, TRes>`.

```csharp
// Server
public override async IAsyncEnumerable<HelloResponse> Chat(
    IAsyncEnumerable<HelloRequest> requests,
    ConnectContext context,
    [EnumeratorCancellation] CancellationToken ct = default)
{
    await foreach (var request in requests.WithCancellation(ct))
    {
        yield return new HelloResponse { Message = $"Echo: {request.Name}" };
    }
}

// Client (half-duplex: send all, then read all)
using var call = client.ChatAsync();
await call.SendAsync(new HelloRequest { Name = "Alice" });
await call.SendAsync(new HelloRequest { Name = "Bob" });
await foreach (var response in call.CompleteAndReadAsync())
{
    Console.WriteLine(response.Message);
}
```

Full-duplex (HTTP/2 only) reads responses while still sending requests:

```csharp
using var call = client.ChatAsync();

var readTask = Task.Run(async () =>
{
    await foreach (var response in call.ReadResponsesAsync())
        Console.WriteLine(response.Message);
});

await call.SendAsync(new HelloRequest { Name = "Alice" });
await call.SendAsync(new HelloRequest { Name = "Bob" });
call.CloseSend();
await readTask;
```

Once the send side is closed (`CloseSend`, `CompleteAndReadAsync`, or `CloseAndReceiveAsync` of a client streaming call), `SendAsync` throws `InvalidOperationException` and sends nothing; the call goes on. A client streaming call is closed once: a second `CloseAndReceiveAsync` throws `InvalidOperationException` too.

### WebSocket Streaming

Client Streaming and Bidirectional Streaming need a request body that streams, which HTTP/1.1 clients and browsers cannot send. The Connect protocol carries these two RPC types over a [WebSocket](https://connectrpc.com/docs/protocol/#websocket-streaming) instead, one RPC per connection. Unary and Server Streaming stay on HTTP.

The server opts in:

```csharp
builder.Services.AddConnectServices(o =>
{
    o.WebSocket.Enabled = true;
    o.WebSocket.AllowedHeaders.Add("Authorization");
    o.WebSocket.AllowedOrigins.Add("https://app.example.com");
});
```

Client streaming and bidi streaming procedures then accept a WebSocket upgrade on their usual path, next to HTTP. The service code does not change.

The client opts in per channel:

```csharp
var options = new ConnectChannelOptions();
options.WebSocket.Enabled = true;
var channel = ConnectChannel.ForAddress("http://localhost:5000", options);
```

`ClientStreamCall` and `BidiStreamCall` are used as before; each call opens its own WebSocket. A client streaming call sends each message when `SendAsync` is called, instead of buffering the messages until `CloseAndReceiveAsync`.

On the server:

- **The handshake is HTTP/1.1.** The listener must offer HTTP/1.1. WebSocket over HTTP/2 (RFC 8441) is not part of the protocol and is refused, but Kestrel offers it to every HTTP/2 client, so a browser that reaches the server over HTTP/2 may attempt it. Serve browser clients from an endpoint that negotiates HTTP/1.1.
- **Request headers** travel in the client's first WebSocket message, because a browser cannot set headers on the handshake. The server accepts only the names in `AllowedHeaders`, which is empty by default, and fails an RPC that sends any other. Never list a header that a proxy sets to identify the user: any client can send a listed header.
- **Origins.** A browser sends a WebSocket handshake without a CORS preflight and attaches the user's cookies, so a handshake is refused with 403 unless the host and port of its `Origin` match its `Host`, or the origin is in `AllowedOrigins`. A handshake without `Origin` is not from a browser and is accepted.
- **Authentication.** HTTP middleware sees only the handshake. Check an RPC's credentials in the service method, from `context.RequestHeaders`.
- **Timeouts** travel in the `connect-timeout-ms` query parameter and reach the service as `context.Timeout`, as on HTTP.
- **Idle clients.** A client that sends no timeout and stops sending keeps its RPC open: the keep-alive pings are answered by the connection, not by the application. `StreamIdleTimeoutMs`, off by default, fails an RPC whose service waits that long for the next request message, as on HTTP.
- **Compression** is not negotiated: messages over WebSocket are sent uncompressed.

On the client:

- **Request headers** in `CallOptions.Headers` are sent in the first WebSocket message, so the server must list them in `AllowedHeaders`. A header the protocol reserves, such as `Cookie`, fails the call.
- **The connection** is not the channel's `HttpClient`. `WebSocket.Configure` receives the `ClientWebSocketOptions` of each call: certificates, a proxy, the keep-alive interval. A header set there with `SetRequestHeader` is sent on the handshake, where HTTP middleware sees it and the allow list does not apply.
- **A refused handshake** fails the call. On .NET 8 and later the error is the Connect error in the response, or the code for its HTTP status; on Unity it is `unavailable`, because the status is not exposed there.
- **Redirects** of the handshake are not followed, on .NET 8 and later and on Unity. An older .NET runtime uses the .NET Standard build, and its `ClientWebSocket` follows them: the call then runs against the host the redirect names, which receives its request headers, credentials included, and its messages.

## Configuration

### Compression

Enable gzip compression for requests:

```csharp
var options = new ConnectChannelOptions
{
    RequestCompressor = new GzipCompressor(),  // compress outgoing requests
    AcceptCompression = true,                  // accept compressed responses (default: true)
};
var channel = ConnectChannel.ForAddress("https://localhost:5000", options);
```

On the server side, `AddConnectServices()` always accepts compressed requests, but responses are not compressed by default because compression spends CPU whether or not the data shrinks. Set `CompressMinBytes` to compress responses of at least that size for clients that accept it:

```csharp
builder.Services.AddConnectServices(o => o.CompressMinBytes = 1024);
```

### Interceptors

#### Client Interceptor

```csharp
public class AuthInterceptor : IClientInterceptor
{
    public async Task<IMessage> InterceptUnaryAsync(
        UnaryRequestContext context,
        Func<UnaryRequestContext, Task<IMessage>> next,
        CancellationToken ct)
    {
        context.Headers["Authorization"] = "Bearer my-token";
        return await next(context);
    }
}

var options = new ConnectChannelOptions
{
    Interceptors = { new AuthInterceptor() }
};
var channel = ConnectChannel.ForAddress("https://localhost:5000", options);
```

#### Server Interceptor

```csharp
public class LoggingInterceptor : IServerInterceptor
{
    public async Task<IMessage> InterceptUnaryAsync(
        UnaryServerContext context,
        Func<UnaryServerContext, Task<IMessage>> next)
    {
        Console.WriteLine($"Calling {context.Procedure}");
        var result = await next(context);
        Console.WriteLine($"Completed {context.Procedure}");
        return result;
    }
}

builder.Services.AddConnectServices(options =>
{
    options.Interceptors.Add(new LoggingInterceptor());
});
```

An `IServerInterceptor` is called for unary RPCs only. An interceptor that every RPC has to pass, such as one that checks who is calling, implements `IStreamingServerInterceptor`, which adds the streaming RPCs: server streaming, client streaming and bidirectional streaming, over HTTP and over a WebSocket.

```csharp
public class AuthInterceptor : IStreamingServerInterceptor
{
    public Task<IMessage> InterceptUnaryAsync(
        UnaryServerContext context,
        Func<UnaryServerContext, Task<IMessage>> next)
    {
        Check(context.Context);
        return next(context);
    }

    public IAsyncEnumerable<IMessage> InterceptStreaming(
        StreamingServerContext context,
        Func<StreamingServerContext, IAsyncEnumerable<IMessage>> next)
    {
        Check(context.Context);
        return next(context);
    }

    private static void Check(ConnectContext context)
    {
        if (!context.RequestHeaders.ContainsKey("authorization"))
            throw new ConnectException(ConnectCode.Unauthenticated, "missing credentials");
    }
}
```

`next` returns the response messages, and `context.Requests` holds the request messages as they arrive: one for a server streaming RPC. An interceptor that replaces `context.Requests` decides what the service reads.

### Timeout

Set a per-call timeout using `CallOptions`. The client enforces the deadline locally
(the call fails with `ConnectCode.DeadlineExceeded`), and the server also receives it
via `Connect-Timeout-Ms`. A service method reads it from `context.Timeout`.

The timeout counts from the moment the call is made. A request that is made later (a Client Streaming call's when it closes, a Bidirectional Streaming call's and a WebSocket call's at its first use) states the time that is left then, and a call that has none left fails without a request.

```csharp
var response = await client.SayHelloAsync(
    new HelloRequest { Name = "World" },
    new CallOptions { Timeout = TimeSpan.FromSeconds(5) });
```

In a Unity WebGL player no timer of the runtime fires, so there the handler ends the request at the deadline. `WebGLFetchHandler` does it with the browser's timer. `UnityWebRequestHandler` gives the deadline to `UnityWebRequest` as its timeout, which counts whole seconds from the moment the request is sent: with it a deadline is rounded up to the next second.

### JSON Codec

Use JSON instead of Protobuf for the wire format.

```csharp
var channel = ConnectChannel.ForAddress(
    "https://localhost:5000",
    new ConnectChannelOptions { Codec = new JsonCodec() });
```

The server supports both `application/proto` and `application/json` content types automatically.

### GET Requests

For idempotent/safe RPCs, use HTTP GET to enable caching.

```csharp
var response = await client.SayHelloAsync(
    new HelloRequest { Name = "World" },
    new CallOptions { UseGet = true });
```

The server registers GET endpoints only for unary methods declared side-effect free in the
proto (`option idempotency_level = NO_SIDE_EFFECTS;`), mirroring connect-go. Exposing
arbitrary unary methods over GET would make state-changing RPCs vulnerable to CSRF. The
request is encoded in query parameters (`?encoding=proto&message=...&base64=1&connect=v1`).

### Health Checks

Map the gRPC-compatible health check endpoint.

```csharp
builder.Services.AddSingleton<ConnectHealthService>();

var app = builder.Build();
app.MapConnectHealthCheck();

// Optionally set per-service status
var health = app.Services.GetRequiredService<ConnectHealthService>();
health.SetStatus("example.GreeterService", HealthStatus.Serving);
```

Clients can check health via `POST /grpc.health.v1.Health/Check` with either Protobuf or JSON.

### Service Reflection

Enable service discovery for tooling and debugging.

```csharp
app.MapConnectReflection();
```

This exposes:
- `GET /connect/v1/services` — JSON list of registered services
- `POST /grpc.reflection.v1.ServerReflection/ServerReflectionInfo` (plus the
  `grpc.reflection.v1alpha` alias) — the standard **gRPC Server Reflection** protocol,
  served as a bidirectional stream over the Connect protocol
  (`application/connect+proto` / `application/connect+json`). `list_services`,
  `file_containing_symbol`, and `file_by_filename` (including the transitive dependency
  closure of each file) are supported; extension lookups (`file_containing_extension`,
  `all_extension_numbers_of_type`) answer an `error_response` with `UNIMPLEMENTED`.

Connect protocol reflection clients interoperate directly, e.g.:

```sh
buf curl --protocol connect --http2-prior-knowledge \
  http://localhost:5000/example.GreeterService/SayHello \
  -d '{"name": "World"}'
```

(`buf curl` uses server reflection by default when no `--schema` is given.) Clients that
only speak native gRPC framing over the reflection endpoint — such as grpcurl's default
mode — are not supported, since ConnectNet serves the Connect protocol, not gRPC framing.

> **Security note** — `MapConnectReflection` and `MapConnectHealthCheck` expose service
> inventory and liveness state with no built-in authentication. Treat them like internal
> admin endpoints: restrict reachability at the infrastructure layer (LB / Ingress ACL,
> private VPC, mTLS) rather than relying on application-level auth. If you only need
> reflection for local development, gate the calls on an environment check.

### Custom Headers and Trailers

```csharp
// Client: send custom headers and read response trailers
var callOptions = new CallOptions
{
    Headers = { ["X-Request-Id"] = "abc123" }
};
var response = await client.SayHelloAsync(new HelloRequest { Name = "World" }, callOptions);
var trailer = callOptions.ResponseTrailers["my-trailer"];

// Server: read request headers and set response trailers
public override Task<HelloResponse> SayHello(HelloRequest request, ConnectContext context)
{
    var requestId = context.RequestHeaders["X-Request-Id"];
    context.ResponseTrailers["my-trailer"] = "value";
    return Task.FromResult(new HelloResponse { Message = $"Hello {request.Name}!" });
}
```

A request header name must be an HTTP token, and a value may hold only tab, space and
visible ASCII. The client fails a call with any other name or value as `invalid_argument`
and sends nothing; encode other data first, for example as base64. Over HTTP it fails the
same way for a name the call sets itself (`Connect-Timeout-Ms`) and for a header of the
request body (`Content-Type`): a request header is sent as given or not at all.

### Error Handling

Errors use the Connect protocol's error model with typed error codes.

```csharp
// Server: throw a ConnectException
throw new ConnectException(ConnectCode.InvalidArgument, "name is required");

// Server: include error details
throw new ConnectException(
    ConnectCode.FailedPrecondition,
    "validation failed",
    new[] { new ConnectErrorDetail("type.googleapis.com/example.Error", errorBytes) });

// Client: catch ConnectException
try
{
    var response = await client.SayHelloAsync(new HelloRequest());
}
catch (ConnectException ex)
{
    Console.WriteLine($"{ex.Code}: {ex.Message}");
    foreach (var detail in ex.Details)
    {
        Console.WriteLine($"  {detail.Type}: {detail.Value.Length} bytes");
    }
}
```

On the client, whatever the server or the network does to a call surfaces as a `ConnectException`: the error the server returned, `deadline_exceeded` when the call's timeout passes, `canceled` when its token is canceled, `unavailable` when the request fails or the connection ends part way through the response, and `invalid_argument` when a response message does not decode.

## Validation

connect-net includes built-in support for [protovalidate](https://github.com/bufbuild/protovalidate) — validate protobuf messages using constraints defined in `.proto` files.

### Define constraints in your proto file

```protobuf
import "buf/validate/validate.proto";

message CreateUserRequest {
  string name = 1 [(buf.validate.field).string.min_len = 3];
  string email = 2 [(buf.validate.field).string.email = true];
  int32 age = 3 [(buf.validate.field).int32 = {gte: 0, lte: 150}];
}
```

### Add the validation interceptor

```csharp
builder.Services.AddConnectServices(options =>
{
    options.Interceptors.Add(new ValidateInterceptor());
});
```

Invalid requests automatically return `ConnectCode.InvalidArgument` with violation details.
A streaming RPC is validated message by message as the service reads its requests: a
message that is not valid ends the call with that error, and the service reads none after it.
Validation runs under the call's cancellation token: it stops when the deadline of the
call passes or the client disconnects.

### Manual validation

```csharp
var validator = new ProtoValidator();
var result = validator.Validate(message);
if (!result.IsValid)
{
    foreach (var violation in result.Violations)
        Console.WriteLine($"{violation.FieldPath}: {violation.Message}");
}
```

Violations carry the structured `buf.validate` field and rule paths (`violation.Field`,
`violation.Rule`, `violation.ToProto()`); `FieldPath` renders the field path the way
protovalidate does, with proto field names: `items[0].name`, `entries["key"]`.

### Custom CEL rules

Every rule of `validate.proto` is evaluated by the built-in CEL engine, including custom
`cel` expressions on messages and fields and predefined rule extensions:

```protobuf
message Range {
  option (buf.validate.message).cel = {
    id: "range"
    message: "min must not exceed max"
    expression: "this.min <= this.max"
  };
  int32 min = 1;
  int32 max = 2 [(buf.validate.field).cel = {
    id: "max.positive"
    expression: "this > 0 ? '' : 'max must be positive'"
  }];
}
```

The environment is the one protovalidate defines: the CEL standard library, the strings
extension, protovalidate's functions (`isEmail`, `isIp`, `unique`, ...), and `this`, `rules`,
`rule` and `now`. Regular expressions are RE2 as protovalidate-go matches them, run by
the validator's own matcher in time linear in the text.

### Schema and evaluation failures

A schema whose rules cannot be compiled (a rule of the wrong type for its field, an
expression that does not type-check, a rule naming a missing field) throws
`ValidationCompilationException` from `Validate`; a rule that fails at runtime or a
cancelled validation throws `ValidationEvaluationException`. Neither is reported as a
violation: a broken schema is never a caller error. A message that asks for more work than
validation is allowed (the evaluation budget, which regular expression matches are
charged to, and the nesting that is followed) throws `ValidationLimitExceededException`, which is a
`ValidationEvaluationException`; the interceptor answers it with `resource_exhausted`, as
the server answers a message over its size limit. `ProtoValidator(ignoreUnsupportedRules: true)` is retained for
compatibility; there are no unsupported rules left to skip.

Upgrading from the handwritten evaluators? The observable changes are listed in
[docs/validation-migration.md](docs/validation-migration.md).

## Architecture

| Package | Target | Description |
|---------|--------|-------------|
| **ConnectNet** | .NET Standard 2.1 | Core library: codecs (`ICodec`, `ProtobufCodec`, `JsonCodec`), errors (`ConnectException`, `ConnectCode`), envelope framing, compression (`GzipCompressor`) |
| **ConnectNet.Client** | .NET Standard 2.1, .NET 8 | Client library: `ConnectChannel`, `CallOptions`, `ClientStreamCall`, `BidiStreamCall`, `StreamingContent` |
| **ConnectNet.Validation** | .NET 10 | protovalidate: `ProtoValidator`, `ValidateInterceptor` |
| **ConnectNet.Server** | .NET 10 | Server library: ASP.NET Core integration, unary/streaming handlers, health checks, reflection |
| **protoc-gen-connect-csharp** | Go | Code generation plugin for `protoc` |

Internal design and design decisions are documented in [docs/design.md](docs/design.md) and
[docs/validation-design.md](docs/validation-design.md).

## Conformance

connect-net passes **100%** of the [connectrpc/conformance](https://github.com/connectrpc/conformance) suite (v1.0.8) in both client and server modes, WebSocket streaming included.

`ConnectNet.Validation` passes every case of the pinned [protovalidate](https://github.com/bufbuild/protovalidate)
conformance suite (2,872 cases, strict error and message comparison) and every required file of the
pinned [cel-spec](https://github.com/cel-expr/cel-spec) corpus (1,958 cases); both run in CI.

## Known issues

**HTTP/2 responses over 64 KiB can stall in Kestrel.** Under load, a response larger than the client's initial stream window occasionally never reaches the client, and the call waits forever. This reproduces with plain ASP.NET Core and `HttpClient` on ASP.NET Core 10.0.12, without this library. Set `CallOptions.Timeout` on such calls so that a stalled call fails.

## Installing

The library is not yet published to NuGet. Build from source and reference the projects directly:

```bash
dotnet build
```

The code generator is a Go binary. Build it and put it on `PATH` so `protoc` can find it:

```bash
cd tools/protoc-gen-connect-csharp
go build -o protoc-gen-connect-csharp .
```

## License

Released under the [MIT License](LICENSE).

`ConnectNet.Validation` and `ConnectNet.Server` hold material of other projects, which stays under the licenses of those projects. [src/ConnectNet.Validation/THIRD-PARTY-NOTICES.txt](src/ConnectNet.Validation/THIRD-PARTY-NOTICES.txt) and [src/ConnectNet.Server/THIRD-PARTY-NOTICES.txt](src/ConnectNet.Server/THIRD-PARTY-NOTICES.txt) list it, and each file is shipped in its package.
