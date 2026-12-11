using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ConnectNet;
using ConnectNet.Client;
using ConnectNet.Server;
using ConnectNet.Tests.Proto;
using ConnectNet.Validation.Interceptors;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// Interceptors on streaming RPCs, over HTTP/2 and over a WebSocket: the validation
/// interceptor, the order interceptors run in, and an interceptor that refuses a call.
/// </summary>
public class StreamingInterceptorTests : IAsyncDisposable
{
    private const string Stream = "/test.Names/Stream";
    private const string Collect = "/test.Names/Collect";
    private const string Chat = "/test.Names/Chat";

    private readonly NamesService _service = new();
    private WebApplication? _app;
    private int _http1Port;
    private int _http2Port;

    private async Task StartAsync(params IServerInterceptor[] interceptors)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1);
            o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2);
        });
        builder.Services.AddConnectServices(o =>
        {
            o.WebSocket.Enabled = true;
            o.Interceptors.AddRange(interceptors);
        });
        builder.Services.AddSingleton(_service);
        _app = builder.Build();
        _app.MapConnectService<NamesService>(new NamesDefinition());
        await _app.StartAsync();

        var ports = _app.Urls.Select(u => new Uri(u).Port).ToArray();
        (_http1Port, _http2Port) = (ports[0], ports[1]);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app != null)
            await _app.DisposeAsync();
    }

    private ConnectChannel Channel(bool webSocket)
    {
        var options = new ConnectChannelOptions();
        if (webSocket)
            options.WebSocket.Enabled = true;
        else
            options.HttpHandler = new PriorKnowledgeHandler(new SocketsHttpHandler());
        return ConnectChannel.ForAddress($"http://127.0.0.1:{(webSocket ? _http1Port : _http2Port)}", options);
    }

    private static StringTestMessage Named(string name) => new()
    {
        Name = name,
        Email = "alice@example.com",
        Code = "abc",
        PrefixVal = "pre_x",
        PatternVal = "abc",
    };

    public static IEnumerable<object[]> Transports => new[] { new object[] { false }, new object[] { true } };

    private static async Task<List<string>> ServerStreamAsync(ConnectChannel channel, StringTestMessage request)
    {
        var messages = new List<string>();
        await foreach (var response in channel.ServerStreamAsync<StringTestMessage, HelloResponse>(Stream, request))
            messages.Add(response.Message);
        return messages;
    }

    private static async Task<string> ClientStreamAsync(ConnectChannel channel, params string[] names)
    {
        using var call = channel.ClientStreamAsync<StringTestMessage, HelloResponse>(Collect);
        foreach (var name in names)
            await call.SendAsync(Named(name));
        return (await call.CloseAndReceiveAsync()).Message;
    }

    private static async Task<List<string>> BidiAsync(ConnectChannel channel, params string[] names)
    {
        using var call = channel.BidiStreamAsync<StringTestMessage, HelloResponse>(Chat);
        foreach (var name in names)
            await call.SendAsync(Named(name));
        var messages = new List<string>();
        await foreach (var response in call.CompleteAndReadAsync())
            messages.Add(response.Message);
        return messages;
    }

    private static void AssertNameIsRefused(ConnectException ex)
    {
        Assert.Equal(ConnectCode.InvalidArgument, ex.Code);
        Assert.Contains("validation failed", ex.Message);
        Assert.Equal("buf.validate.Violations", Assert.Single(ex.Details).Type);
    }

    [Fact]
    public async Task Validation_ServerStream_RefusesARequestThatIsNotValid()
    {
        await StartAsync(new ValidateInterceptor());
        using var channel = Channel(webSocket: false);

        Assert.Equal(new[] { "Alice", "Alice" }, await ServerStreamAsync(channel, Named("Alice")));
        AssertNameIsRefused(await Assert.ThrowsAsync<ConnectException>(() => ServerStreamAsync(channel, Named("Al"))));

        Assert.Equal(new[] { "Alice" }, _service.Read);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Validation_ClientStream_EndsTheCallAtAMessageThatIsNotValid(bool webSocket)
    {
        await StartAsync(new ValidateInterceptor());
        using var channel = Channel(webSocket);

        Assert.Equal("Alice,Bob", await ClientStreamAsync(channel, "Alice", "Bob"));
        _service.Read.Clear();
        AssertNameIsRefused(await Assert.ThrowsAsync<ConnectException>(() => ClientStreamAsync(channel, "Carol", "Al", "Dave")));

        // The service read what came before the message, and nothing after it.
        Assert.Equal(new[] { "Carol" }, _service.Read);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Validation_Bidi_EndsTheCallAtAMessageThatIsNotValid(bool webSocket)
    {
        await StartAsync(new ValidateInterceptor());
        using var channel = Channel(webSocket);

        Assert.Equal(new[] { "Alice", "Bob" }, await BidiAsync(channel, "Alice", "Bob"));
        _service.Read.Clear();
        AssertNameIsRefused(await Assert.ThrowsAsync<ConnectException>(() => BidiAsync(channel, "Carol", "Al", "Dave")));

        Assert.Equal(new[] { "Carol" }, _service.Read);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Interceptors_RunInTheOrderTheyAreConfigured_AndAUnaryOneIsNotCalled(bool webSocket)
    {
        var log = new ConcurrentQueue<string>();
        await StartAsync(new Recording("outer", log), new UnaryOnly(log), new Recording("inner", log));
        using var channel = Channel(webSocket);

        Assert.Equal("Alice", await ClientStreamAsync(channel, "Alice"));

        // A request passes the first interceptor first and a response passes it last.
        Assert.Equal(
            new[] { "outer: call", "inner: call", "outer: request Alice", "inner: request Alice", "inner: response Alice", "outer: response Alice" },
            log);
    }

    public static IEnumerable<object[]> Kinds => new[]
    {
        new object[] { "server-stream", false },
        new object[] { "client-stream", false },
        new object[] { "client-stream", true },
        new object[] { "bidi", false },
        new object[] { "bidi", true },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task InterceptorThatRefusesTheCall_KeepsItFromTheService(string kind, bool webSocket)
    {
        await StartAsync(new Refusing());
        using var channel = Channel(webSocket);

        var ex = await Assert.ThrowsAsync<ConnectException>(() => kind switch
        {
            "server-stream" => ServerStreamAsync(channel, Named("Alice")),
            "client-stream" => ClientStreamAsync(channel, "Alice"),
            _ => BidiAsync(channel, "Alice"),
        });

        Assert.Equal(ConnectCode.Unauthenticated, ex.Code);
        Assert.Equal(0, _service.Calls);
    }

    [Fact]
    public async Task InterceptorThatHandsOnNoRequest_FailsAServerStreamAsTheServersFault()
    {
        await StartAsync(new Dropping());
        using var channel = Channel(webSocket: false);

        var ex = await Assert.ThrowsAsync<ConnectException>(() => ServerStreamAsync(channel, Named("Alice")));

        Assert.Equal(ConnectCode.Internal, ex.Code);
        Assert.Equal(0, _service.Calls);
    }

    private sealed class PriorKnowledgeHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            return base.SendAsync(request, ct);
        }
    }

    /// <summary>Writes down when it is called and each message that passes it.</summary>
    private sealed class Recording(string name, ConcurrentQueue<string> log) : IStreamingServerInterceptor
    {
        public Task<IMessage> InterceptUnaryAsync(UnaryServerContext context, Func<UnaryServerContext, Task<IMessage>> next)
            => next(context);

        public async IAsyncEnumerable<IMessage> InterceptStreaming(
            StreamingServerContext context, Func<StreamingServerContext, IAsyncEnumerable<IMessage>> next)
        {
            log.Enqueue($"{name}: call");
            context.Requests = Requests(context.Requests);
            await foreach (var response in next(context))
            {
                log.Enqueue($"{name}: response {((HelloResponse)response).Message}");
                yield return response;
            }
        }

        private async IAsyncEnumerable<IMessage> Requests(IAsyncEnumerable<IMessage> requests)
        {
            await foreach (var request in requests)
            {
                log.Enqueue($"{name}: request {((StringTestMessage)request).Name}");
                yield return request;
            }
        }
    }

    private sealed class UnaryOnly(ConcurrentQueue<string> log) : IServerInterceptor
    {
        public Task<IMessage> InterceptUnaryAsync(UnaryServerContext context, Func<UnaryServerContext, Task<IMessage>> next)
        {
            log.Enqueue("unary only: call");
            return next(context);
        }
    }

    private sealed class Refusing : IStreamingServerInterceptor
    {
        public Task<IMessage> InterceptUnaryAsync(UnaryServerContext context, Func<UnaryServerContext, Task<IMessage>> next)
            => throw new ConnectException(ConnectCode.Unauthenticated, "who is calling?");

        public IAsyncEnumerable<IMessage> InterceptStreaming(
            StreamingServerContext context, Func<StreamingServerContext, IAsyncEnumerable<IMessage>> next)
            => throw new ConnectException(ConnectCode.Unauthenticated, "who is calling?");
    }

    private sealed class Dropping : IStreamingServerInterceptor
    {
        public Task<IMessage> InterceptUnaryAsync(UnaryServerContext context, Func<UnaryServerContext, Task<IMessage>> next)
            => next(context);

        public IAsyncEnumerable<IMessage> InterceptStreaming(
            StreamingServerContext context, Func<StreamingServerContext, IAsyncEnumerable<IMessage>> next)
        {
            context.Requests = None();
            return next(context);
        }

        private static async IAsyncEnumerable<IMessage> None()
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class NamesService
    {
        private int _calls;

        /// <summary>How many RPCs reached the service.</summary>
        public int Calls => Volatile.Read(ref _calls);

        /// <summary>The names of the request messages the service has read.</summary>
        public ConcurrentQueue<string> Read { get; } = new();

        public async IAsyncEnumerable<IMessage> Stream(IMessage request, ConnectContext context)
        {
            Interlocked.Increment(ref _calls);
            var name = ((StringTestMessage)request).Name;
            Read.Enqueue(name);
            yield return new HelloResponse { Message = name };
            await Task.Yield();
            yield return new HelloResponse { Message = name };
        }

        public async Task<IMessage> Collect(IAsyncEnumerable<IMessage> requests, ConnectContext context)
        {
            Interlocked.Increment(ref _calls);
            var names = new List<string>();
            await foreach (var request in requests)
            {
                Read.Enqueue(((StringTestMessage)request).Name);
                names.Add(((StringTestMessage)request).Name);
            }
            return new HelloResponse { Message = string.Join(",", names) };
        }

        public async IAsyncEnumerable<IMessage> Chat(IAsyncEnumerable<IMessage> requests, ConnectContext context)
        {
            Interlocked.Increment(ref _calls);
            await foreach (var request in requests)
            {
                Read.Enqueue(((StringTestMessage)request).Name);
                yield return new HelloResponse { Message = ((StringTestMessage)request).Name };
            }
        }
    }

    private sealed class NamesDefinition : IConnectServiceDefinition
    {
        public string ServiceName => "test.Names";

        public IReadOnlyList<ConnectMethodDescriptor> Methods { get; } = new[]
        {
            new ConnectMethodDescriptor(Stream, StringTestMessage.Parser, ConnectMethodType.ServerStreaming,
                serverStreamHandler: (service, request, context) => ((NamesService)service).Stream(request, context)),
            new ConnectMethodDescriptor(Collect, StringTestMessage.Parser, ConnectMethodType.ClientStreaming,
                clientStreamHandler: (service, requests, context) => ((NamesService)service).Collect(requests, context)),
            new ConnectMethodDescriptor(Chat, StringTestMessage.Parser, ConnectMethodType.BidiStreaming,
                bidiStreamHandler: (service, requests, context) => ((NamesService)service).Chat(requests, context)),
        };
    }
}
