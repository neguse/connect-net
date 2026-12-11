using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ConnectNet;
using ConnectNet.Server;
using ConnectNet.Tests.Proto;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// The server side of WebSocket streaming, driven message by message over a real socket.
/// </summary>
public class WebSocketServerTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private WebApplication _app = null!;
    private int _port;
    private readonly WebSocketGreeter _greeter = new();

    public async Task InitializeAsync()
    {
        _app = await StartAsync(o =>
        {
            o.WebSocket.Enabled = true;
            o.WebSocket.AllowedHeaders.Add("Authorization");
            o.WebSocket.AllowedOrigins.Add("https://app.example.com");
            o.MessageReceiveLimit = 1024;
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
        app.MapConnectService<WebSocketGreeter>(GreeterServiceDefinition.Instance);
        await app.StartAsync();
        return app;
    }

    private async Task<ClientWebSocket> ConnectAsync(
        string procedure, string subprotocols = "connectrpc.1+json", string query = "", Action<ClientWebSocketOptions>? configure = null, int? port = null)
    {
        var socket = new ClientWebSocket();
        foreach (var subprotocol in subprotocols.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            socket.Options.AddSubProtocol(subprotocol.Trim());
        }
        socket.Options.CollectHttpResponseDetails = true;
        configure?.Invoke(socket.Options);
        using var cts = new CancellationTokenSource(Patience);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port ?? _port}/example.GreeterService/{procedure}{query}"), cts.Token);
        return socket;
    }

    private async Task<HttpStatusCode> RefusedStatusAsync(
        string procedure, string subprotocols = "connectrpc.1+json", Action<ClientWebSocketOptions>? configure = null, int? port = null)
    {
        using var socket = new ClientWebSocket();
        foreach (var subprotocol in subprotocols.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            socket.Options.AddSubProtocol(subprotocol.Trim());
        }
        socket.Options.CollectHttpResponseDetails = true;
        configure?.Invoke(socket.Options);
        using var cts = new CancellationTokenSource(Patience);
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(
            new Uri($"ws://127.0.0.1:{port ?? _port}/example.GreeterService/{procedure}"), cts.Token));
        return socket.HttpStatusCode;
    }

    private static Task SendTextAsync(WebSocket socket, string message)
        => socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

    private static Task SendBinaryAsync(WebSocket socket, byte marker, IMessage message)
    {
        var body = message.ToByteArray();
        var framed = new byte[body.Length + 1];
        framed[0] = marker;
        body.CopyTo(framed, 1);
        return socket.SendAsync(framed, WebSocketMessageType.Binary, true, CancellationToken.None);
    }

    /// <summary>Reads one whole message. A Close frame reads as a null payload.</summary>
    private static async Task<(WebSocketMessageType type, byte[]? payload)> ReceiveAsync(WebSocket socket)
    {
        using var cts = new CancellationTokenSource(Patience);
        using var message = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cts.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                return (result.MessageType, null);
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return (result.MessageType, message.ToArray());
        }
    }

    private static async Task<string> ReceiveTextAsync(WebSocket socket)
    {
        var (type, payload) = await ReceiveAsync(socket);
        Assert.Equal(WebSocketMessageType.Text, type);
        return Encoding.UTF8.GetString(payload!);
    }

    private static async Task<WebSocketCloseStatus?> ReceiveCloseAsync(WebSocket socket)
    {
        var (type, _) = await ReceiveAsync(socket);
        Assert.Equal(WebSocketMessageType.Close, type);
        return socket.CloseStatus;
    }

    private static JsonElement EndStream(string message)
    {
        Assert.StartsWith("S", message);
        return JsonDocument.Parse(message.Substring(1)).RootElement;
    }

    private static string? BodyMessage(string body)
    {
        Assert.StartsWith("B", body);
        return JsonDocument.Parse(body.Substring(1)).RootElement.GetProperty("message").GetString();
    }

    private static string? ErrorCode(string endStream)
        => EndStream(endStream).TryGetProperty("error", out var error) ? error.GetProperty("code").GetString() : null;

    [Fact]
    public async Task Bidi_Json_InterleavesRequestsAndResponses()
    {
        using var socket = await ConnectAsync("Chat");
        Assert.Equal("connectrpc.1+json", socket.SubProtocol);

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "B{\"name\":\"one\"}");
        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        Assert.Equal("Echo: one", BodyMessage(await ReceiveTextAsync(socket)));

        await SendTextAsync(socket, "B{\"name\":\"two\"}");
        Assert.Equal("Echo: two", BodyMessage(await ReceiveTextAsync(socket)));

        await SendTextAsync(socket, "C");
        Assert.Null(ErrorCode(await ReceiveTextAsync(socket)));
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task ClientStream_Proto_SendsBodiesInBinaryFramesAndTheRestAsText()
    {
        using var socket = await ConnectAsync("CollectHellos", "connectrpc.1+proto, connectrpc.1+json");
        Assert.Equal("connectrpc.1+proto", socket.SubProtocol);

        await SendTextAsync(socket, "M[[\"authorization\", \"Bearer token\"]]");
        await SendBinaryAsync(socket, (byte)'B', new HelloRequest { Name = "a" });
        await SendBinaryAsync(socket, (byte)'B', new HelloRequest { Name = "b" });
        await SendTextAsync(socket, "C");

        Assert.Equal("M[[\"x-seen-authorization\",\"Bearer token\"]]", await ReceiveTextAsync(socket));
        var (type, payload) = await ReceiveAsync(socket);
        Assert.Equal(WebSocketMessageType.Binary, type);
        Assert.Equal((byte)'B', payload![0]);
        Assert.Equal("a,b", HelloResponse.Parser.ParseFrom(payload, 1, payload.Length - 1).Message);

        var endStream = EndStream(await ReceiveTextAsync(socket));
        Assert.False(endStream.TryGetProperty("error", out _));
        Assert.Equal("2", endStream.GetProperty("metadata").GetProperty("x-count")[0].GetString());
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task Metadata_OutsideTheAllowList_FailsTheRpcAsAProtocolError()
    {
        using var socket = await ConnectAsync("Chat");

        await SendTextAsync(socket, "M[[\"x-unlisted\", \"a\"]]");

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        var endStream = EndStream(await ReceiveTextAsync(socket));
        Assert.Equal("internal", endStream.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("x-unlisted", endStream.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(WebSocketCloseStatus.ProtocolError, await ReceiveCloseAsync(socket));
    }

    [Theory]
    [InlineData("a\\r\\nb")]
    [InlineData("\\u0000")]
    [InlineData("café")]
    public async Task BinaryMetadata_ThatIsNotAHeaderValue_FailsTheRpcAsAProtocolError(string value)
    {
        await using var app = await StartAsync(o =>
        {
            o.WebSocket.Enabled = true;
            o.WebSocket.AllowedHeaders.Add("X-Data-Bin");
        });
        using var socket = await ConnectAsync("CollectHellos", port: new Uri(app.Urls.First()).Port);

        await SendTextAsync(socket, "M[[\"x-data-bin\", \"" + value + "\"]]");
        await SendTextAsync(socket, "C");

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        var endStream = EndStream(await ReceiveTextAsync(socket));
        Assert.Equal("internal", endStream.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("x-data-bin", endStream.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(WebSocketCloseStatus.ProtocolError, await ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task BinaryMetadata_ReachesTheServiceAsItWasSent()
    {
        await using var app = await StartAsync(o =>
        {
            o.WebSocket.Enabled = true;
            o.WebSocket.AllowedHeaders.Add("X-Data-Bin");
        });
        using var socket = await ConnectAsync("CollectHellos", port: new Uri(app.Urls.First()).Port);

        await SendTextAsync(socket, "M[[\"x-data-bin\", \"AQID/+8=\"]]");
        await SendTextAsync(socket, "C");

        var metadata = await ReceiveTextAsync(socket);
        Assert.StartsWith("M", metadata);
        var entry = Assert.Single(JsonDocument.Parse(metadata.Substring(1)).RootElement.EnumerateArray());
        Assert.Equal(new[] { "x-seen-data-bin", "AQID/+8=" }, entry.EnumerateArray().Select(e => e.GetString()));
    }

    [Theory]
    [InlineData("a\r\nb")]
    [InlineData("\0")]
    [InlineData("café")]
    public async Task BinaryResponseHeader_ThatIsNotAHeaderValue_IsNotSent(string value)
    {
        _greeter.ResponseHeader = "X-Out-Bin";
        _greeter.ResponseHeaderValue = value;
        using var socket = await ConnectAsync("CollectHellos");

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "C");

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        await ReceiveTextAsync(socket);
        Assert.Null(ErrorCode(await ReceiveTextAsync(socket)));
    }

    [Fact]
    public async Task HandshakeHeaders_ReachTheServiceWithoutTheAllowList()
    {
        using var socket = await ConnectAsync("CollectHellos", configure: o => o.SetRequestHeader("Authorization", "Bearer handshake"));

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "C");

        Assert.Equal("M[[\"x-seen-authorization\",\"Bearer handshake\"]]", await ReceiveTextAsync(socket));
    }

    [Theory]
    [InlineData("B{}", "first message is B, expected M")]
    [InlineData("X", "unknown marker 0x58")]
    [InlineData("M{}", "M message is not an array of string arrays")]
    public async Task FirstMessage_ThatIsNotMetadata_IsAProtocolError(string first, string reason)
    {
        using var socket = await ConnectAsync("Chat");

        await SendTextAsync(socket, first);

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        var error = EndStream(await ReceiveTextAsync(socket)).GetProperty("error");
        Assert.Equal("internal", error.GetProperty("code").GetString());
        Assert.Equal("protocol error: " + reason, error.GetProperty("message").GetString());
        Assert.Equal(WebSocketCloseStatus.ProtocolError, await ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task Body_ThatDoesNotDecode_IsInvalidArgument()
    {
        using var socket = await ConnectAsync("Chat");

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "B{\"name\":");

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        Assert.Equal("invalid_argument", ErrorCode(await ReceiveTextAsync(socket)));
        Assert.Equal(WebSocketCloseStatus.ProtocolError, await ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task Message_AfterC_IsAProtocolError()
    {
        _greeter.HoldResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var socket = await ConnectAsync("CollectHellos");

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "C");
        await SendTextAsync(socket, "B{\"name\":\"late\"}");

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        Assert.Equal("internal", ErrorCode(await ReceiveTextAsync(socket)));
        Assert.Equal(WebSocketCloseStatus.ProtocolError, await ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task Message_OverTheReceiveLimit_ClosesWith1009()
    {
        using var socket = await ConnectAsync("Chat");

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "B{\"name\":\"" + new string('a', 2048) + "\"}");

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        Assert.Equal("resource_exhausted", ErrorCode(await ReceiveTextAsync(socket)));
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, await ReceiveCloseAsync(socket));
    }

    [Theory]
    [InlineData("SayHello")]
    [InlineData("SayHelloStream")]
    public async Task UnaryAndServerStreamingProcedures_AreRefusedInBandWithoutWaitingForMetadata(string procedure)
    {
        using var socket = await ConnectAsync(procedure);

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        Assert.Equal("unimplemented", ErrorCode(await ReceiveTextAsync(socket)));
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await ReceiveCloseAsync(socket));
    }

    [Theory]
    [InlineData("?connect-timeout-ms=abc", "invalid_argument")]
    [InlineData("?connect-timeout-ms=", "invalid_argument")]
    [InlineData("?connect-timeout-ms=1&connect-timeout-ms=2", "invalid_argument")]
    [InlineData("?connect-timeout-ms=0", "deadline_exceeded")]
    public async Task Deadline_ThatIsInvalidOrZero_IsRefusedInBand(string query, string code)
    {
        using var socket = await ConnectAsync("Chat", query: query);

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        Assert.Equal(code, ErrorCode(await ReceiveTextAsync(socket)));
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task Deadline_ExpiresEvenBeforeTheClientSendsMetadata()
    {
        using var socket = await ConnectAsync("Chat", query: "?unknown=1&connect-timeout-ms=200");

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        Assert.Equal("deadline_exceeded", ErrorCode(await ReceiveTextAsync(socket)));
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task Deadline_ReachesTheServiceAsItsTimeout()
    {
        using var socket = await ConnectAsync("CollectHellos", query: "?connect-timeout-ms=30000",
            configure: o => o.SetRequestHeader("Connect-Timeout-Ms", "1"));

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "C");

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        await ReceiveAsync(socket);
        Assert.Equal(TimeSpan.FromSeconds(30), _greeter.LastTimeout);
    }

    [Theory]
    [InlineData("Chat")]
    [InlineData("CollectHellos")]
    public async Task ClientThatStopsSending_FailsTheRpcAfterTheIdleTimeout(string procedure)
    {
        await using var app = await StartAsync(o =>
        {
            o.WebSocket.Enabled = true;
            o.StreamIdleTimeoutMs = 300;
        });
        using var socket = await ConnectAsync(procedure, port: new Uri(app.Urls.First()).Port);

        // No timeout in the handshake, and no C: nothing else ends this RPC.
        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "B{\"name\":\"one\"}");
        if (procedure == "Chat")
        {
            Assert.Equal("M[]", await ReceiveTextAsync(socket));
            Assert.Equal("Echo: one", BodyMessage(await ReceiveTextAsync(socket)));
        }
        else
        {
            Assert.Equal("M[]", await ReceiveTextAsync(socket));
        }

        var end = EndStream(await ReceiveTextAsync(socket)).GetProperty("error");
        Assert.Equal("deadline_exceeded", end.GetProperty("code").GetString());
        Assert.Equal("stream idle timeout exceeded (300 ms)", end.GetProperty("message").GetString());
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await ReceiveCloseAsync(socket));
    }

    [Fact]
    public async Task ClientThatKeepsSending_OutlastsTheIdleTimeout()
    {
        await using var app = await StartAsync(o =>
        {
            o.WebSocket.Enabled = true;
            o.StreamIdleTimeoutMs = 2000;
        });
        using var socket = await ConnectAsync("Chat", port: new Uri(app.Urls.First()).Port);

        // The messages take longer than the timeout together. Each gap is a small part of it,
        // so that a run that stalls between two of them does not look idle.
        await SendTextAsync(socket, "M[]");
        for (int i = 0; i < 10; i++)
        {
            await SendTextAsync(socket, "B{\"name\":\"" + i + "\"}");
            if (i == 0)
                Assert.Equal("M[]", await ReceiveTextAsync(socket));
            Assert.Equal("Echo: " + i, BodyMessage(await ReceiveTextAsync(socket)));
            await Task.Delay(250);
        }

        await SendTextAsync(socket, "C");
        Assert.Null(ErrorCode(await ReceiveTextAsync(socket)));
    }

    [Fact]
    public async Task ClientThatEndedItsStream_IsNotIdle()
    {
        await using var app = await StartAsync(o =>
        {
            o.WebSocket.Enabled = true;
            o.StreamIdleTimeoutMs = 200;
        });
        _greeter.HoldResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var socket = await ConnectAsync("CollectHellos", port: new Uri(app.Urls.First()).Port);

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "B{\"name\":\"one\"}");
        await SendTextAsync(socket, "C");
        await Task.Delay(600);
        _greeter.HoldResponse.SetResult();

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        Assert.Equal("one", BodyMessage(await ReceiveTextAsync(socket)));
        Assert.Null(ErrorCode(await ReceiveTextAsync(socket)));
    }

    [Fact]
    public async Task ClientClose_BeforeTheEndOfTheStream_CancelsTheRpc()
    {
        _greeter.Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var socket = await ConnectAsync("Chat");

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "B{\"name\":\"one\"}");
        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        await ReceiveTextAsync(socket);

        using var cts = new CancellationTokenSource(Patience);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);

        await _greeter.Canceled.Task.WaitAsync(Patience);
    }

    [Fact]
    public async Task ResponseHeader_ReservedForTheProtocol_FailsTheRpc()
    {
        _greeter.ResponseHeader = "Connect-Custom";
        using var socket = await ConnectAsync("CollectHellos");

        await SendTextAsync(socket, "M[]");
        await SendTextAsync(socket, "C");

        Assert.Equal("M[]", await ReceiveTextAsync(socket));
        Assert.Equal("internal", ErrorCode(await ReceiveTextAsync(socket)));
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await ReceiveCloseAsync(socket));
    }

    [Theory]
    [InlineData("graphql-ws")]
    [InlineData("connectrpc.1+msgpack")]
    [InlineData("connectrpc.1+JSON")]
    [InlineData("CONNECTRPC.1+json")]
    public async Task Handshake_WithoutASupportedSubprotocol_IsRefusedWith400(string subprotocol)
    {
        Assert.Equal(HttpStatusCode.BadRequest, await RefusedStatusAsync("Chat", subprotocol));
    }

    [Fact]
    public async Task Handshake_SkipsTokensItDoesNotSupport()
    {
        using var socket = await ConnectAsync("Chat", "graphql-ws, connectrpc.1+msgpack, connectrpc.1+json, connectrpc.1+proto");

        Assert.Equal("connectrpc.1+json", socket.SubProtocol);
    }

    [Theory]
    [InlineData("https://evil.example.com")]
    [InlineData("null")]
    [InlineData("http://127.0.0.1")]
    public async Task Handshake_FromAnotherOrigin_IsRefusedWith403(string origin)
    {
        Assert.Equal(HttpStatusCode.Forbidden,
            await RefusedStatusAsync("Chat", configure: o => o.SetRequestHeader("Origin", origin)));
        Assert.Equal(HttpStatusCode.Forbidden,
            await RefusedStatusAsync("SayHello", configure: o => o.SetRequestHeader("Origin", origin)));
    }

    [Fact]
    public async Task Handshake_FromTheSameHostAndPort_IsAccepted()
    {
        // The scheme is not compared: behind a TLS-terminating proxy the page is https.
        using var socket = await ConnectAsync("Chat", configure: o => o.SetRequestHeader("Origin", $"https://127.0.0.1:{_port}"));

        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task Handshake_FromAnAllowedOrigin_IsAccepted()
    {
        using var socket = await ConnectAsync("Chat", configure: o => o.SetRequestHeader("Origin", "https://APP.example.com"));

        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task Get_WithoutAnUpgrade_KeepsItsHttpMeaning()
    {
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };

        var message = Uri.EscapeDataString("{\"name\":\"get\"}");
        var unary = await client.GetAsync($"/example.GreeterService/SayHello?connect=v1&encoding=json&message={message}");
        Assert.Equal(HttpStatusCode.OK, unary.StatusCode);

        var streaming = await client.GetAsync("/example.GreeterService/Chat");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, streaming.StatusCode);
    }

    [Fact]
    public async Task Handshake_IsNotUpgraded_WhenWebSocketIsOff()
    {
        await using var app = await StartAsync(_ => { });
        var port = new Uri(app.Urls.First()).Port;

        Assert.Equal(HttpStatusCode.MethodNotAllowed, await RefusedStatusAsync("Chat", port: port));
    }

    private sealed class WebSocketGreeter : GreeterServiceBase
    {
        public TaskCompletionSource? HoldResponse;
        public TaskCompletionSource? Canceled;
        public string? ResponseHeader;
        public string ResponseHeaderValue = "value";
        public TimeSpan? LastTimeout;

        public override Task<HelloResponse> SayHello(HelloRequest request, ConnectContext context)
            => Task.FromResult(new HelloResponse { Message = request.Name });

        public override async Task<HelloResponse> CollectHellos(IAsyncEnumerable<HelloRequest> requests, ConnectContext context)
        {
            LastTimeout = context.Timeout;
            var names = new List<string>();
            await foreach (var request in requests)
            {
                names.Add(request.Name);
            }
            if (HoldResponse != null)
                await HoldResponse.Task.WaitAsync(context.CancellationToken);

            if (context.RequestHeaders.TryGetValue("authorization", out var authorization))
                context.ResponseHeaders["X-Seen-Authorization"] = authorization;
            if (context.RequestHeaders.TryGetValue("x-data-bin", out var data))
                context.ResponseHeaders["X-Seen-Data-Bin"] = data;
            if (ResponseHeader != null)
                context.ResponseHeaders[ResponseHeader] = ResponseHeaderValue;
            context.ResponseTrailers["x-count"] = names.Count.ToString();
            return new HelloResponse { Message = string.Join(",", names) };
        }

        public override async IAsyncEnumerable<HelloResponse> Chat(
            IAsyncEnumerable<HelloRequest> requests, ConnectContext context, [EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                await foreach (var request in requests.WithCancellation(ct))
                {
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
