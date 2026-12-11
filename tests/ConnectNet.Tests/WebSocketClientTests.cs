using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ConnectNet;
using ConnectNet.Client;
using ConnectNet.Server;
using ConnectNet.Tests.Proto;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// The client side of WebSocket streaming against this library's server, over HTTP/1.1.
/// </summary>
public class WebSocketClientTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private WebApplication _app = null!;
    private int _port;
    private readonly StreamingGreeter _greeter = new();

    public async Task InitializeAsync()
    {
        _app = await StartAsync(o =>
        {
            o.WebSocket.Enabled = true;
            o.WebSocket.AllowedHeaders.Add("Authorization");
            o.WebSocket.AllowedHeaders.Add("X-Trace-Bin");
        });
        _port = new Uri(_app.Urls.First()).Port;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private async Task<WebApplication> StartAsync(Action<ConnectServerOptions> configure)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1));
        builder.Services.AddConnectServices(configure);
        builder.Services.AddSingleton(_greeter);
        var app = builder.Build();
        app.MapConnectService<StreamingGreeter>(GreeterServiceDefinition.Instance);
        await app.StartAsync();
        return app;
    }

    private (GreeterServiceClient client, ConnectChannel channel) Client(
        ICodec? codec = null, int? port = null, Action<System.Net.WebSockets.ClientWebSocketOptions>? configure = null)
    {
        var options = new ConnectChannelOptions { Codec = codec };
        options.WebSocket.Enabled = true;
        options.WebSocket.Configure = configure;
        var channel = ConnectChannel.ForAddress($"http://127.0.0.1:{port ?? _port}", options);
        return (new GreeterServiceClient(channel), channel);
    }

    public static IEnumerable<object[]> Codecs => new[]
    {
        new object[] { new ProtobufCodec() },
        new object[] { new JsonCodec() },
    };

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task Bidi_InterleavesRequestsAndResponsesOverHttp1(ICodec codec)
    {
        var (client, channel) = Client(codec);
        using (channel)
        using (var call = client.ChatAsync())
        {
            await using var responses = call.ReadResponsesAsync().GetAsyncEnumerator();

            await call.SendAsync(new HelloRequest { Name = "one" });
            Assert.True(await responses.MoveNextAsync());
            Assert.Equal("Echo: one", responses.Current.Message);

            await call.SendAsync(new HelloRequest { Name = "two" });
            Assert.True(await responses.MoveNextAsync());
            Assert.Equal("Echo: two", responses.Current.Message);

            call.CloseSend();
            Assert.False(await responses.MoveNextAsync());
        }
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task ClientStream_ReturnsTheResponseWithHeadersAndTrailers(ICodec codec)
    {
        var (client, channel) = Client(codec);
        var options = new CallOptions { Headers = { ["Authorization"] = "Bearer token" } };
        using (channel)
        using (var call = client.CollectHellosAsync(options))
        {
            await call.SendAsync(new HelloRequest { Name = "a" });
            await call.SendAsync(new HelloRequest { Name = "b" });
            var response = await call.CloseAndReceiveAsync();

            Assert.Equal("a,b", response.Message);
            Assert.Equal("Bearer token", options.ResponseHeaders["x-seen-authorization"]);
            Assert.Equal("2", options.ResponseTrailers["x-count"]);
        }
    }

    [Fact]
    public async Task ClientStream_SendsEachMessageWhenItIsSent()
    {
        _greeter.Received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (client, channel) = Client();
        using (channel)
        using (var call = client.CollectHellosAsync())
        {
            await call.SendAsync(new HelloRequest { Name = "early" });

            Assert.Equal("early", await _greeter.Received.Task.WaitAsync(Patience));
            Assert.Equal("early", (await call.CloseAndReceiveAsync()).Message);
        }
    }

    [Fact]
    public async Task UnaryAndServerStreaming_StayOnHttp()
    {
        var (client, channel) = Client();
        using (channel)
        {
            Assert.Equal("unary", (await client.SayHelloAsync(new HelloRequest { Name = "unary" })).Message);

            var messages = new List<string>();
            await foreach (var response in client.SayHelloStreamAsync(new HelloRequest { Name = "stream" }))
            {
                messages.Add(response.Message);
            }
            Assert.Equal(new[] { "stream", "stream" }, messages);
        }
    }

    [Fact]
    public async Task ErrorFromTheService_IsThrownWithItsCodeAndTrailers()
    {
        var (client, channel) = Client();
        var options = new CallOptions();
        using (channel)
        using (var call = client.CollectHellosAsync(options))
        {
            await call.SendAsync(new HelloRequest { Name = "fail" });

            var ex = await Assert.ThrowsAsync<ConnectException>(() => call.CloseAndReceiveAsync());
            Assert.Equal(ConnectCode.FailedPrecondition, ex.Code);
            Assert.Equal("asked to fail", ex.Message);
            Assert.Equal("1", options.ResponseTrailers["x-count"]);
        }
    }

    [Fact]
    public async Task Bidi_ErrorInTheMiddle_EndsTheResponsesAndTheSends()
    {
        var (client, channel) = Client();
        using (channel)
        using (var call = client.ChatAsync())
        {
            await using var responses = call.ReadResponsesAsync().GetAsyncEnumerator();
            await call.SendAsync(new HelloRequest { Name = "one" });
            Assert.True(await responses.MoveNextAsync());

            await call.SendAsync(new HelloRequest { Name = "fail" });
            var ex = await Assert.ThrowsAsync<ConnectException>(async () => await responses.MoveNextAsync());
            Assert.Equal(ConnectCode.FailedPrecondition, ex.Code);

            var sendError = await Assert.ThrowsAsync<ConnectException>(() => call.SendAsync(new HelloRequest { Name = "late" }));
            Assert.Equal(ConnectCode.FailedPrecondition, sendError.Code);
        }
    }

    [Fact]
    public async Task RequestHeader_OutsideTheServersAllowList_FailsTheRpc()
    {
        var (client, channel) = Client();
        using (channel)
        using (var call = client.CollectHellosAsync(new CallOptions { Headers = { ["X-Unlisted"] = "a" } }))
        {
            var ex = await Assert.ThrowsAsync<ConnectException>(() => call.CloseAndReceiveAsync());

            Assert.Equal(ConnectCode.Internal, ex.Code);
            Assert.Contains("x-unlisted", ex.Message);
        }
    }

    [Theory]
    [InlineData("Cookie", "a=b")]
    [InlineData("Bad Key", "a")]
    [InlineData("X-Test", "café")]
    [InlineData("X-Data-Bin", "a\r\nb")]
    [InlineData("X-Data-Bin", "café")]
    public async Task RequestHeader_TheProtocolCannotCarry_FailsTheRpcBeforeConnecting(string name, string value)
    {
        var (client, channel) = Client(port: 1);
        using (channel)
        using (var call = client.ChatAsync(new CallOptions { Headers = { [name] = value } }))
        {
            var ex = await Assert.ThrowsAsync<ConnectException>(() => call.SendAsync(new HelloRequest { Name = "a" }));

            Assert.Equal(ConnectCode.InvalidArgument, ex.Code);
            Assert.Contains(name, ex.Message);
        }
    }

    [Fact]
    public async Task Timeout_ReachesTheService()
    {
        var (client, channel) = Client();
        using (channel)
        using (var call = client.CollectHellosAsync(new CallOptions { Timeout = TimeSpan.FromSeconds(30) }))
        {
            await call.CloseAndReceiveAsync();

            // What it took to connect is gone from the 30 s.
            Assert.InRange(_greeter.LastTimeout!.Value, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task Timeout_OfACallFirstUsedSomeTimeIn_ReachesTheServiceAsTheTimeThatIsLeft()
    {
        var (client, channel) = Client();
        using (channel)
        using (var call = client.CollectHellosAsync(new CallOptions { Timeout = TimeSpan.FromSeconds(30) }))
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 300)
            {
                await Task.Delay(10);
            }

            await call.CloseAndReceiveAsync();

            Assert.InRange(_greeter.LastTimeout!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(29_700));
        }
    }

    [Fact]
    public async Task Call_FirstUsedAfterItsDeadline_IsDeadlineExceeded_AndDoesNotConnect()
    {
        _greeter.LastTimeout = null;
        var (client, channel) = Client();
        using (channel)
        using (var call = client.CollectHellosAsync(new CallOptions { Timeout = TimeSpan.FromMilliseconds(50) }))
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 100)
            {
                await Task.Delay(10);
            }

            var ended = await Assert.ThrowsAsync<ConnectException>(() => call.CloseAndReceiveAsync());

            Assert.Equal(ConnectCode.DeadlineExceeded, ended.Code);
            Assert.Null(_greeter.LastTimeout);
        }
    }

    [Fact]
    public async Task Timeout_ThatExpires_IsDeadlineExceededAndCancelsTheService()
    {
        _greeter.Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (client, channel) = Client();
        using (channel)
        using (var call = client.CollectHellosAsync(new CallOptions { Timeout = TimeSpan.FromMilliseconds(300) }))
        {
            await call.SendAsync(new HelloRequest { Name = "hang" });

            var ex = await Assert.ThrowsAsync<ConnectException>(() => call.CloseAndReceiveAsync());
            Assert.Equal(ConnectCode.DeadlineExceeded, ex.Code);
            await _greeter.Canceled.Task.WaitAsync(Patience);
        }
    }

    [Fact]
    public async Task Cancellation_IsCanceledAndCancelsTheService()
    {
        _greeter.Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var (client, channel) = Client();
        using (channel)
        using (var call = client.ChatAsync(ct: cts.Token))
        {
            await using var responses = call.ReadResponsesAsync().GetAsyncEnumerator();
            await call.SendAsync(new HelloRequest { Name = "one" });
            Assert.True(await responses.MoveNextAsync());

            cts.Cancel();

            var ex = await Assert.ThrowsAsync<ConnectException>(async () => await responses.MoveNextAsync());
            Assert.Equal(ConnectCode.Canceled, ex.Code);
            await _greeter.Canceled.Task.WaitAsync(Patience);
        }
    }

    [Fact]
    public async Task CancelingTheRead_CancelsTheRpc()
    {
        _greeter.Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var (client, channel) = Client();
        using (channel)
        using (var call = client.ChatAsync())
        {
            await using var responses = call.ReadResponsesAsync(cts.Token).GetAsyncEnumerator();
            await call.SendAsync(new HelloRequest { Name = "one" });
            Assert.True(await responses.MoveNextAsync());

            cts.Cancel();

            var ex = await Assert.ThrowsAsync<ConnectException>(async () => await responses.MoveNextAsync());
            Assert.Equal(ConnectCode.Canceled, ex.Code);
            await _greeter.Canceled.Task.WaitAsync(Patience);
        }
    }

    [Fact]
    public async Task Dispose_BeforeTheEndOfTheStream_CancelsTheService()
    {
        _greeter.Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (client, channel) = Client();
        using (channel)
        {
            var call = client.ChatAsync();
            await call.SendAsync(new HelloRequest { Name = "one" });
            await call.WaitForResponseAsync();

            call.Dispose();

            await _greeter.Canceled.Task.WaitAsync(Patience);
            var ex = await Assert.ThrowsAsync<ConnectException>(() => call.SendAsync(new HelloRequest { Name = "two" }));
            Assert.Equal(ConnectCode.Canceled, ex.Code);
        }
    }

    [Fact]
    public async Task CallThatIsNeverUsed_DoesNotConnect()
    {
        var (client, channel) = Client(port: 1);
        using (channel)
        {
            client.ChatAsync().Dispose();
            client.CollectHellosAsync().Dispose();
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Handshake_ThatIsNotAnswered_EndsWithTheTokenOfARead()
    {
        // A server that accepts the connection and never answers the handshake.
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var (client, channel) = Client(port: ((IPEndPoint)listener.LocalEndpoint).Port);
            using (channel)
            using (var call = client.ChatAsync())
            using (var cancellation = new CancellationTokenSource(200))
            {
                async Task ReadAsync()
                {
                    await foreach (var _ in call.ReadResponsesAsync(cancellation.Token)) { }
                }

                var ex = await Assert.ThrowsAsync<ConnectException>(() => ReadAsync().WaitAsync(Patience));

                Assert.Equal(ConnectCode.Canceled, ex.Code);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Handshake_ThatTheServerRefuses_FailsTheRpcWithTheCodeOfItsHttpStatus()
    {
        var (client, channel) = Client(configure: o => o.SetRequestHeader("Origin", "https://evil.example.com"));
        using (channel)
        using (var call = client.ChatAsync())
        {
            var ex = await Assert.ThrowsAsync<ConnectException>(() => call.SendAsync(new HelloRequest { Name = "a" }));

            Assert.Equal(ConnectCode.PermissionDenied, ex.Code);
        }
    }

    [Fact]
    public async Task Handshake_RefusedWithAConnectError_FailsTheRpcWithThatError()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1));
        await using var gateway = builder.Build();
        gateway.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync("{\"code\":\"resource_exhausted\",\"message\":\"too many connections\"}");
        });
        await gateway.StartAsync();

        var (client, channel) = Client(port: new Uri(gateway.Urls.First()).Port);
        using (channel)
        using (var call = client.CollectHellosAsync())
        {
            var ex = await Assert.ThrowsAsync<ConnectException>(() => call.CloseAndReceiveAsync());

            Assert.Equal(ConnectCode.ResourceExhausted, ex.Code);
            Assert.Equal("too many connections", ex.Message);
        }
    }

    [Fact]
    public async Task Configure_SetsHandshakeHeaders_WhichNeedNoPlaceOnTheAllowList()
    {
        var (client, channel) = Client(configure: o => o.SetRequestHeader("X-Api-Key", "handshake"));
        var options = new CallOptions();
        using (channel)
        using (var call = client.CollectHellosAsync(options))
        {
            await call.CloseAndReceiveAsync();

            Assert.Equal("handshake", options.ResponseHeaders["x-seen-api-key"]);
        }
    }

    [Fact]
    public async Task Server_WithoutWebSocket_FailsTheRpc()
    {
        await using var app = await StartAsync(_ => { });
        var (client, channel) = Client(port: new Uri(app.Urls.First()).Port);
        using (channel)
        using (var call = client.ChatAsync())
        {
            var ex = await Assert.ThrowsAsync<ConnectException>(() => call.SendAsync(new HelloRequest { Name = "a" }));

            Assert.Equal(ConnectCode.Unknown, ex.Code);
            Assert.Equal("HTTP 405", ex.Message);
        }
    }

    [Fact]
    public async Task Server_ThatIsNotThere_FailsEveryOperationAsUnavailable()
    {
        var (client, channel) = Client(port: 1);
        using (channel)
        using (var call = client.ChatAsync())
        {
            var readError = await Assert.ThrowsAsync<ConnectException>(async () =>
            {
                await foreach (var _ in call.ReadResponsesAsync())
                {
                }
            });
            Assert.Equal(ConnectCode.Unavailable, readError.Code);

            var waitError = await Assert.ThrowsAsync<ConnectException>(() => call.WaitForResponseAsync());
            Assert.Equal(ConnectCode.Unavailable, waitError.Code);
        }
    }

    [Fact]
    public async Task Redirect_OfTheHandshake_IsNotFollowed()
    {
        // Following it would send the request headers to a host the caller did not name.
        var redirected = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1));
        await using var redirector = builder.Build();
        redirector.Run(context =>
        {
            Interlocked.Increment(ref redirected);
            context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
            context.Response.Headers.Location = $"http://127.0.0.1:{_port}{context.Request.Path}";
            return Task.CompletedTask;
        });
        await redirector.StartAsync();

        _greeter.Received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (client, channel) = Client(port: new Uri(redirector.Urls.First()).Port);
        using (channel)
        using (var call = client.CollectHellosAsync())
        {
            await call.SendAsync(new HelloRequest { Name = "a" }).ContinueWith(_ => { });
            var ex = await Assert.ThrowsAsync<ConnectException>(() => call.CloseAndReceiveAsync());

            Assert.Equal("HTTP 307", ex.Message);
            Assert.Equal(1, redirected);
            Assert.False(_greeter.Received.Task.IsCompleted);
        }
    }

    [Theory]
    [InlineData("http://example.com", "/pkg.Service/Method", null, "ws://example.com/pkg.Service/Method")]
    [InlineData("https://example.com", "/pkg.Service/Method", null, "wss://example.com/pkg.Service/Method")]
    [InlineData("http://example.com:8080/rpc", "/pkg.Service/Method", null, "ws://example.com:8080/rpc/pkg.Service/Method")]
    [InlineData("https://example.com:8443", "/pkg.Service/Method", 1500L, "wss://example.com:8443/pkg.Service/Method?connect-timeout-ms=1500")]
    [InlineData("http://example.com", "/pkg.Service/Method", 9_999_999_999L, "ws://example.com/pkg.Service/Method?connect-timeout-ms=9999999999")]
    [InlineData("http://example.com", "/pkg.Service/Method", 10_000_000_000L, "ws://example.com/pkg.Service/Method")]
    public void BuildUri_IsTheProceduresUrlAsAWebSocketUrl(string baseUri, string procedure, long? timeoutMs, string expected)
    {
        var uri = WebSocketCall<HelloRequest, HelloResponse>.BuildUri(new Uri(baseUri), procedure, timeoutMs);

        Assert.Equal(expected, uri.AbsoluteUri);
    }

    [Fact]
    public void RequestMetadata_LowersKeysTrimsValuesAndMergesKeysThatDifferInCase()
    {
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = " Bearer token\t",
            ["X-Tag"] = "a",
            ["x-tag"] = "b",
            ["X-Trace-Bin"] = "AQID",
        };

        var metadata = WebSocketCall<HelloRequest, HelloResponse>.RequestMetadata(headers);

        Assert.Equal(new[]
        {
            new KeyValuePair<string, string>("authorization", "Bearer token"),
            new KeyValuePair<string, string>("x-tag", "a,b"),
            new KeyValuePair<string, string>("x-trace-bin", "AQID"),
        }, metadata);
    }

    [Fact]
    public async Task ResponseQueue_HoldsOneMessageUntilItIsRead()
    {
        var queue = new ResponseQueue<string>();

        await queue.WriteAsync("one", CancellationToken.None);
        var second = queue.WriteAsync("two", CancellationToken.None);
        Assert.False(second.IsCompleted);

        Assert.Equal((true, "one"), await queue.ReadAsync(CancellationToken.None));
        await second.WaitAsync(Patience);
        Assert.Equal((true, "two"), await queue.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ResponseQueue_ReportsItsEndAfterTheQueuedMessage_EveryTime()
    {
        var queue = new ResponseQueue<string>();
        var failure = new ConnectException(ConnectCode.Aborted, "over");

        await queue.WriteAsync("one", CancellationToken.None);
        queue.Complete(failure);
        queue.Complete(null);

        Assert.Equal((true, "one"), await queue.ReadAsync(CancellationToken.None));
        Assert.Same(failure, await Assert.ThrowsAsync<ConnectException>(() => queue.ReadAsync(CancellationToken.None)));
        Assert.Same(failure, await Assert.ThrowsAsync<ConnectException>(() => queue.ReadAsync(CancellationToken.None)));
    }

    [Fact]
    public async Task ResponseQueue_EndWithoutError_ReadsAsNoMessage()
    {
        var queue = new ResponseQueue<string>();
        var read = queue.ReadAsync(CancellationToken.None);
        Assert.False(read.IsCompleted);

        queue.Complete(null);

        Assert.False((await read.WaitAsync(Patience)).hasItem);
        Assert.False((await queue.ReadAsync(CancellationToken.None)).hasItem);
    }

    private sealed class StreamingGreeter : GreeterServiceBase
    {
        public TaskCompletionSource? Canceled;
        public TaskCompletionSource<string>? Received;
        public TimeSpan? LastTimeout;

        public override Task<HelloResponse> SayHello(HelloRequest request, ConnectContext context)
            => Task.FromResult(new HelloResponse { Message = request.Name });

        public override async IAsyncEnumerable<HelloResponse> SayHelloStream(
            HelloRequest request, ConnectContext context, [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new HelloResponse { Message = request.Name };
            await Task.Yield();
            yield return new HelloResponse { Message = request.Name };
        }

        public override async Task<HelloResponse> CollectHellos(IAsyncEnumerable<HelloRequest> requests, ConnectContext context)
        {
            LastTimeout = context.Timeout;
            var names = new List<string>();
            try
            {
                await foreach (var request in requests)
                {
                    names.Add(request.Name);
                    Received?.TrySetResult(request.Name);
                    if (request.Name == "hang")
                        await Task.Delay(Timeout.Infinite, context.CancellationToken);
                }
            }
            finally
            {
                if (context.CancellationToken.IsCancellationRequested)
                    Canceled?.TrySetResult();
            }

            if (context.RequestHeaders.TryGetValue("authorization", out var authorization))
                context.ResponseHeaders["X-Seen-Authorization"] = authorization;
            if (context.RequestHeaders.TryGetValue("x-api-key", out var apiKey))
                context.ResponseHeaders["X-Seen-Api-Key"] = apiKey;
            context.ResponseTrailers["x-count"] = names.Count.ToString();
            if (names.Contains("fail"))
                throw new ConnectException(ConnectCode.FailedPrecondition, "asked to fail");
            return new HelloResponse { Message = string.Join(",", names) };
        }

        public override async IAsyncEnumerable<HelloResponse> Chat(
            IAsyncEnumerable<HelloRequest> requests, ConnectContext context, [EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                await foreach (var request in requests.WithCancellation(ct))
                {
                    if (request.Name == "fail")
                        throw new ConnectException(ConnectCode.FailedPrecondition, "asked to fail");
                    yield return new HelloResponse { Message = $"Echo: {request.Name}" };
                }
            }
            finally
            {
                if (context.CancellationToken.IsCancellationRequested)
                    Canceled?.TrySetResult();
            }
        }
    }
}
