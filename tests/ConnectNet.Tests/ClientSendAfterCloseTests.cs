using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ConnectNet;
using ConnectNet.Client;
using ConnectNet.Server;
using ConnectNet.Tests.Proto;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// What a streaming call does with a message once its send side is closed, over HTTP/2 and
/// over a WebSocket.
/// </summary>
public class ClientSendAfterCloseTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private int _http1Port;
    private int _http2Port;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1);
            o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2);
        });
        builder.Services.AddConnectServices(o => o.WebSocket.Enabled = true);
        builder.Services.AddSingleton<EchoGreeter>();
        _app = builder.Build();
        _app.MapConnectService<EchoGreeter>(GreeterServiceDefinition.Instance);
        await _app.StartAsync();

        var ports = _app.Urls.Select(u => new Uri(u).Port).ToArray();
        (_http1Port, _http2Port) = (ports[0], ports[1]);
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private (GreeterServiceClient client, IDisposable lifetime) Client(bool webSocket)
    {
        var options = new ConnectChannelOptions();
        if (webSocket)
            options.WebSocket.Enabled = true;
        else
            options.HttpHandler = new PriorKnowledgeHandler(new SocketsHttpHandler());
        var channel = ConnectChannel.ForAddress($"http://127.0.0.1:{(webSocket ? _http1Port : _http2Port)}", options);
        return (new GreeterServiceClient(channel), channel);
    }

    public static IEnumerable<object[]> Transports => new[] { new object[] { false }, new object[] { true } };

    private static async Task<List<string>> ReadAllAsync(BidiStreamCall<HelloRequest, HelloResponse> call)
    {
        var messages = new List<string>();
        await foreach (var response in call.ReadResponsesAsync())
            messages.Add(response.Message);
        return messages;
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Bidi_SendAfterCloseSend_IsRefusedAndTheCallGoesOn(bool webSocket)
    {
        var (client, lifetime) = Client(webSocket);
        using (lifetime)
        {
            using var call = client.ChatAsync();
            await call.SendAsync(new HelloRequest { Name = "a" });
            call.CloseSend();

            await Assert.ThrowsAsync<InvalidOperationException>(() => call.SendAsync(new HelloRequest { Name = "b" }));

            Assert.Equal(new[] { "Echo: a" }, await ReadAllAsync(call));
        }
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Bidi_SendAfterCloseSend_BeforeTheCallStarted_IsRefused(bool webSocket)
    {
        var (client, lifetime) = Client(webSocket);
        using (lifetime)
        {
            using var call = client.ChatAsync();
            call.CloseSend();

            await Assert.ThrowsAsync<InvalidOperationException>(() => call.SendAsync(new HelloRequest { Name = "a" }));

            Assert.Empty(await ReadAllAsync(call));
        }
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task ClientStream_SendAfterItIsClosed_IsRefused(bool webSocket)
    {
        var (client, lifetime) = Client(webSocket);
        using (lifetime)
        {
            using var call = client.CollectHellosAsync();
            await call.SendAsync(new HelloRequest { Name = "a" });
            Assert.Equal("a", (await call.CloseAndReceiveAsync()).Message);

            await Assert.ThrowsAsync<InvalidOperationException>(() => call.SendAsync(new HelloRequest { Name = "b" }));
        }
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task ClientStream_ClosedTwice_IsRefusedTheSecondTime(bool webSocket)
    {
        var (client, lifetime) = Client(webSocket);
        using (lifetime)
        {
            using var call = client.CollectHellosAsync();
            await call.SendAsync(new HelloRequest { Name = "a" });
            Assert.Equal("a", (await call.CloseAndReceiveAsync()).Message);

            await Assert.ThrowsAsync<InvalidOperationException>(() => call.CloseAndReceiveAsync());

            Assert.Equal(1, _app.Services.GetRequiredService<EchoGreeter>().Collected);
        }
    }

    private sealed class PriorKnowledgeHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            return base.SendAsync(request, ct);
        }
    }

    private sealed class EchoGreeter : GreeterServiceBase
    {
        private int _collected;

        /// <summary>How many client streaming calls the service has been given.</summary>
        public int Collected => Volatile.Read(ref _collected);

        public override async Task<HelloResponse> CollectHellos(IAsyncEnumerable<HelloRequest> requests, ConnectContext context)
        {
            Interlocked.Increment(ref _collected);
            var names = new List<string>();
            await foreach (var request in requests)
                names.Add(request.Name);
            return new HelloResponse { Message = string.Join(",", names) };
        }

        public override async IAsyncEnumerable<HelloResponse> Chat(
            IAsyncEnumerable<HelloRequest> requests, ConnectContext context, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var request in requests.WithCancellation(ct))
                yield return new HelloResponse { Message = $"Echo: {request.Name}" };
        }
    }
}
