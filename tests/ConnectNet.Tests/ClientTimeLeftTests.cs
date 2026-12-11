using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// A call counts its timeout from the moment it is made. Its request may be made later: a
/// client stream's when the call closes, a bidi stream's at its first use. The request states
/// the time the call has left then, and a call that has none left makes no request.
/// </summary>
public class ClientTimeLeftTests
{
    private const string Procedure = "/example.GreeterService/SayHello";

    /// <summary>Answers every call kind and keeps the timeout each request stated.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        /// <summary>Connect-Timeout-Ms of each request, or null for a request without one.</summary>
        public List<long?> Timeouts { get; } = new();

        // The token is not looked at: a request that gets here is one that was made.
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Timeouts.Add(request.Headers.TryGetValues("Connect-Timeout-Ms", out var values) ? long.Parse(values.Single()) : null);
            if (request.Content != null)
                _ = request.Content.ReadAsStreamAsync(CancellationToken.None);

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

    private readonly RecordingHandler _handler = new();

    private ConnectChannel Channel() => ConnectChannel.ForAddress("http://time.test", new ConnectChannelOptions { HttpHandler = _handler });

    /// <summary>Returns when at least this much of a call made before it has passed.</summary>
    private static async Task Pass(int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < milliseconds)
        {
            await Task.Delay(10);
        }
    }

    public static IEnumerable<object[]> KindsThatRequestAtOnce() => new[]
    {
        new object[] { "unary" }, new object[] { "unary-get" }, new object[] { "server-stream" },
    };

    [Theory]
    [MemberData(nameof(KindsThatRequestAtOnce))]
    public async Task RequestMadeWithItsCall_StatesTheTimeout(string kind)
    {
        using var channel = Channel();
        var options = new CallOptions { Timeout = TimeSpan.FromSeconds(5), UseGet = kind == "unary-get" };

        if (kind == "server-stream")
        {
            await foreach (var _ in channel.ServerStreamAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest(), options)) { }
        }
        else
        {
            await channel.UnaryAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest(), options);
        }

        // What it took to make the request is gone from the 5 s.
        Assert.InRange(Assert.Single(_handler.Timeouts)!.Value, 4000, 5000);
    }

    [Fact]
    public async Task ClientStream_ClosedSomeTimeIntoTheCall_StatesTheTimeThatIsLeft()
    {
        using var channel = Channel();
        using var call = channel.ClientStreamAsync<HelloRequest, HelloResponse>(
            Procedure, new CallOptions { Timeout = TimeSpan.FromSeconds(5) });
        await call.SendAsync(new HelloRequest());
        await Pass(300);

        await call.CloseAndReceiveAsync();

        Assert.InRange(Assert.Single(_handler.Timeouts)!.Value, 1, 4700);
    }

    [Fact]
    public async Task BidiStream_FirstUsedSomeTimeIntoTheCall_StatesTheTimeThatIsLeft()
    {
        using var channel = Channel();
        using var call = channel.BidiStreamAsync<HelloRequest, HelloResponse>(
            Procedure, new CallOptions { Timeout = TimeSpan.FromSeconds(5) });
        await Pass(300);

        await foreach (var _ in call.CompleteAndReadAsync()) { }

        Assert.InRange(Assert.Single(_handler.Timeouts)!.Value, 1, 4700);
    }

    [Fact]
    public async Task CallWithoutATimeout_StatesNone()
    {
        using var channel = Channel();
        using var call = channel.ClientStreamAsync<HelloRequest, HelloResponse>(Procedure, new CallOptions());

        await call.CloseAndReceiveAsync();

        Assert.Null(Assert.Single(_handler.Timeouts));
    }

    [Fact]
    public async Task ClientStream_ClosedAfterItsDeadline_IsDeadlineExceeded_AndMakesNoRequest()
    {
        using var channel = Channel();
        using var call = channel.ClientStreamAsync<HelloRequest, HelloResponse>(
            Procedure, new CallOptions { Timeout = TimeSpan.FromMilliseconds(50) });
        await Pass(100);

        var ended = await Assert.ThrowsAsync<ConnectException>(() => call.CloseAndReceiveAsync());

        Assert.Equal(ConnectCode.DeadlineExceeded, ended.Code);
        Assert.Empty(_handler.Timeouts);
    }

    [Fact]
    public async Task BidiStream_FirstUsedAfterItsDeadline_IsDeadlineExceeded_AndMakesNoRequest()
    {
        using var channel = Channel();
        using var call = channel.BidiStreamAsync<HelloRequest, HelloResponse>(
            Procedure, new CallOptions { Timeout = TimeSpan.FromMilliseconds(50) });
        await Pass(100);

        var ended = await Assert.ThrowsAsync<ConnectException>(async () =>
        {
            await foreach (var _ in call.CompleteAndReadAsync()) { }
        });

        Assert.Equal(ConnectCode.DeadlineExceeded, ended.Code);
        Assert.Empty(_handler.Timeouts);
    }
}
