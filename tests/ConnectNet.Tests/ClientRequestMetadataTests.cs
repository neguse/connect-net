using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ConnectNet;
using ConnectNet.Client;
using ConnectNet.Tests.Proto;
using Google.Protobuf;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// Request metadata goes out as HTTP headers, and the runtime writes a header value as it is
/// given. The client refuses a name or a value that is not one header before anything is sent.
/// </summary>
public class ClientRequestMetadataTests
{
    private const string Procedure = "/example.GreeterService/SayHello";

    /// <summary>Answers every call kind and keeps the request headers it saw.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<HttpRequestHeaders> Seen { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request.Headers);
            if (request.Content != null)
                _ = request.Content.ReadAsStreamAsync(ct);

            var streaming = request.Content?.Headers.ContentType?.MediaType == "application/connect+proto";
            var message = new HelloResponse { Message = "hi" }.ToByteArray();
            using var body = new MemoryStream();
            if (streaming)
            {
                await Envelope.WriteAsync(body, 0x00, message);
                await Envelope.WriteAsync(body, Envelope.FlagEndStream, Encoding.UTF8.GetBytes("{}"));
            }
            else
            {
                body.Write(message);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body.ToArray())
                {
                    Headers = { ContentType = new MediaTypeHeaderValue(streaming ? "application/connect+proto" : "application/proto") }
                }
            };
        }
    }

    private static async Task CallAsync(string kind, ConnectChannel channel, CallOptions options)
    {
        switch (kind)
        {
            case "unary":
                await channel.UnaryAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest(), options);
                break;
            case "unary-get":
                options.UseGet = true;
                await channel.UnaryAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest(), options);
                break;
            case "server-stream":
                await foreach (var _ in channel.ServerStreamAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest(), options)) { }
                break;
            case "client-stream":
            {
                using var call = channel.ClientStreamAsync<HelloRequest, HelloResponse>(Procedure, options);
                await call.SendAsync(new HelloRequest());
                await call.CloseAndReceiveAsync();
                break;
            }
            case "bidi":
            {
                using var call = channel.BidiStreamAsync<HelloRequest, HelloResponse>(Procedure, options);
                await call.SendAsync(new HelloRequest());
                await foreach (var _ in call.CompleteAndReadAsync()) { }
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static readonly string[] Kinds = { "unary", "unary-get", "server-stream", "client-stream", "bidi" };

    private static readonly (string Name, string Value)[] NotOneHeader =
    {
        ("x-tenant", "a\r\nx-injected: 1"),
        ("x-tenant", "a\nb"),
        ("x-tenant", "a\rb"),
        ("x-tenant", "a\0b"),
        ("x-tenant", "café"),
        ("x-tenant\r\nx-injected", "1"),
        ("x tenant", "a"),
        ("", "a"),
    };

    public static IEnumerable<object[]> KindsAndBadHeaders() =>
        from kind in Kinds
        from header in NotOneHeader
        select new object[] { kind, header.Name, header.Value };

    public static IEnumerable<object[]> AllKinds() => Kinds.Select(kind => new object[] { kind });

    [Theory]
    [MemberData(nameof(KindsAndBadHeaders))]
    public async Task MetadataThatIsNotOneHeader_IsRefusedBeforeSending(string kind, string name, string value)
    {
        var handler = new RecordingHandler();
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions { HttpHandler = handler });
        var options = new CallOptions { Headers = { ["x-before"] = "1", [name] = value } };

        var ex = await Assert.ThrowsAsync<ConnectException>(() => CallAsync(kind, channel, options));

        Assert.Equal(ConnectCode.InvalidArgument, ex.Code);
        Assert.Empty(handler.Seen);
    }

    private static readonly string[] NotTheCallers =
    {
        // Headers of the request body, which the request headers do not take.
        "Content-Type", "content-length", "Content-Encoding",
        // A header the call sets itself.
        "Connect-Timeout-Ms", "connect-timeout-ms",
    };

    public static IEnumerable<object[]> KindsAndNamesNotTheCallers() =>
        from kind in Kinds
        from name in NotTheCallers
        select new object[] { kind, name };

    [Theory]
    [MemberData(nameof(KindsAndNamesNotTheCallers))]
    public async Task MetadataNamedAfterAHeaderOfTheCall_IsRefusedBeforeSending(string kind, string name)
    {
        var handler = new RecordingHandler();
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions { HttpHandler = handler });
        var options = new CallOptions { Timeout = TimeSpan.FromSeconds(30), Headers = { ["x-before"] = "1", [name] = "1" } };

        var ex = await Assert.ThrowsAsync<ConnectException>(() => CallAsync(kind, channel, options));

        Assert.Equal(ConnectCode.InvalidArgument, ex.Code);
        Assert.Empty(handler.Seen);
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task MetadataNamesThatDifferInCase_AreOneHeaderWithTwoValues(string kind)
    {
        var handler = new RecordingHandler();
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions { HttpHandler = handler });
        var options = new CallOptions { Headers = { ["x-tag"] = "a", ["X-Tag"] = "b" } };

        await CallAsync(kind, channel, options);

        Assert.Equal(new[] { "a", "b" }, Assert.Single(handler.Seen).GetValues("x-tag").OrderBy(v => v));
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task Metadata_IsSentAsGiven(string kind)
    {
        var handler = new RecordingHandler();
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions { HttpHandler = handler });
        var options = new CallOptions
        {
            Headers =
            {
                ["Authorization"] = "Bearer abc.def~",
                ["x-note"] = "a tab\tand a space",
                ["x-empty"] = "",
                ["x-trace-bin"] = "AAEC/w==",
            },
        };

        await CallAsync(kind, channel, options);

        var seen = Assert.Single(handler.Seen);
        Assert.Equal("Bearer abc.def~", Assert.Single(seen.GetValues("Authorization")));
        Assert.Equal("a tab\tand a space", Assert.Single(seen.GetValues("x-note")));
        Assert.Equal("", Assert.Single(seen.GetValues("x-empty")));
        Assert.Equal("AAEC/w==", Assert.Single(seen.GetValues("x-trace-bin")));
    }
}
