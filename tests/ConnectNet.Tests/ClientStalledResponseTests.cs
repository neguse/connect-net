using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using ConnectNet;
using ConnectNet.Client;
using ConnectNet.Tests.Proto;
using Google.Protobuf;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// A response that stops arriving does not hold a call past its deadline or its cancellation,
/// whichever kind of call it is, on a handler whose body reads do not end for their token.
/// </summary>
public class ClientStalledResponseTests
{
    private const string Procedure = "/example.GreeterService/SayHello";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    public enum Call
    {
        Unary,
        UnaryGet,
        ServerStream,
        ClientStream,
        Bidi,
    }

    public enum Ending
    {
        Deadline,
        Cancellation,
    }

    /// <summary>What a read that is waiting for the body does when the response is disposed.</summary>
    public enum WhenDisposed
    {
        /// <summary>It fails, as a connection that was closed under it does.</summary>
        Fails,
        /// <summary>It reports the end of the body.</summary>
        Ends,
    }

    public static TheoryData<Call, Ending, WhenDisposed> Cases()
    {
        var cases = new TheoryData<Call, Ending, WhenDisposed>();
        foreach (var call in Enum.GetValues<Call>())
            foreach (var ending in Enum.GetValues<Ending>())
                foreach (var whenDisposed in Enum.GetValues<WhenDisposed>())
                    cases.Add(call, ending, whenDisposed);
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task StalledResponse_EndsWithTheCall(Call call, Ending ending, WhenDisposed whenDisposed)
    {
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions
        {
            HttpHandler = new Responder(_ => Stalled(streaming: call >= Call.ServerStream, whenDisposed)),
        });
        using var cancellation = new CancellationTokenSource();
        var options = new CallOptions();
        if (ending == Ending.Deadline)
            options.Timeout = TimeSpan.FromMilliseconds(200);
        else
            cancellation.CancelAfter(200);

        var ex = await Assert.ThrowsAsync<ConnectException>(
            () => RunAsync(channel, call, options, cancellation.Token).WaitAsync(Patience));

        Assert.Equal(ending == Ending.Deadline ? ConnectCode.DeadlineExceeded : ConnectCode.Canceled, ex.Code);
    }

    [Theory]
    [InlineData(WhenDisposed.Fails)]
    [InlineData(WhenDisposed.Ends)]
    public async Task StalledResponse_EndsWithTheTokenOfABidiRead(WhenDisposed whenDisposed)
    {
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions
        {
            HttpHandler = new Responder(_ => Stalled(streaming: true, whenDisposed)),
        });
        using var cancellation = new CancellationTokenSource(200);
        using var stream = channel.BidiStreamAsync<HelloRequest, HelloResponse>(Procedure);

        async Task ReadAsync()
        {
            await foreach (var _ in stream.CompleteAndReadAsync(cancellation.Token)) { }
        }

        var ex = await Assert.ThrowsAsync<ConnectException>(() => ReadAsync().WaitAsync(Patience));

        Assert.Equal(ConnectCode.Canceled, ex.Code);
    }

    [Fact]
    public async Task ResponseThatDoesNotStart_EndsWithTheTokenOfABidiRead()
    {
        // The headers never arrive, and nothing but the call's own token ends the request.
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions
        {
            HttpHandler = new NeverResponds(),
        });
        using var cancellation = new CancellationTokenSource(200);
        using var stream = channel.BidiStreamAsync<HelloRequest, HelloResponse>(Procedure);

        async Task ReadAsync()
        {
            await foreach (var _ in stream.ReadResponsesAsync(cancellation.Token)) { }
        }

        var ex = await Assert.ThrowsAsync<ConnectException>(() => ReadAsync().WaitAsync(Patience));

        Assert.Equal(ConnectCode.Canceled, ex.Code);
    }

    [Fact]
    public async Task ServerError_ThatArrivesInTime_IsStillTheCallsError()
    {
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions
        {
            HttpHandler = new Responder(_ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new ByteArrayContent("{\"code\":\"not_found\",\"message\":\"no such greeting\"}"u8.ToArray()),
                };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return response;
            }),
        });

        var ex = await Assert.ThrowsAsync<ConnectException>(() => channel.UnaryAsync<HelloRequest, HelloResponse>(
            Procedure, new HelloRequest(), new CallOptions { Timeout = TimeSpan.FromSeconds(30) }));

        Assert.Equal(ConnectCode.NotFound, ex.Code);
        Assert.Equal("no such greeting", ex.Message);
    }

    [Fact]
    public async Task FailureOnceTheDeadlineHasPassed_IsTheDeadline()
    {
        using var scope = new ClientCallScope(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        await Task.Delay(300);

        // What a handler's own timeout reports, and what a read reports whose response was disposed.
        foreach (var failure in new Exception[]
        {
            new HttpRequestException("Request timeout"),
            new InvalidOperationException("Operation aborted."),
            new ConnectException(ConnectCode.Internal, "stream ended without EndStream envelope"),
        })
        {
            Assert.True(scope.ShouldNormalize(failure));
            Assert.Equal(ConnectCode.DeadlineExceeded, Assert.IsType<ConnectException>(scope.Normalize(failure)).Code);
        }
    }

    [Fact]
    public void FailureOnceTheCallIsCanceled_IsTheCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var scope = new ClientCallScope(TimeSpan.FromSeconds(30), cancellation.Token);
        cancellation.Cancel();

        var failure = new InvalidOperationException("Operation aborted.");

        Assert.True(scope.ShouldNormalize(failure));
        Assert.Equal(ConnectCode.Canceled, Assert.IsType<ConnectException>(scope.Normalize(failure)).Code);
    }

    [Fact]
    public void FailureOfACallThatIsStillOn_IsItself()
    {
        using var scope = new ClientCallScope(TimeSpan.FromSeconds(30), CancellationToken.None);

        var unknown = new InvalidOperationException("not the call's doing");
        var fromTheServer = new ConnectException(ConnectCode.NotFound, "no such greeting");

        Assert.False(scope.ShouldNormalize(unknown));
        Assert.Same(fromTheServer, scope.Normalize(fromTheServer));
        Assert.Equal(ConnectCode.Unavailable, Assert.IsType<ConnectException>(scope.Normalize(new HttpRequestException("refused"))).Code);
    }

    private static async Task RunAsync(ConnectChannel channel, Call call, CallOptions options, CancellationToken ct)
    {
        switch (call)
        {
            case Call.Unary:
                await channel.UnaryAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest(), options, ct);
                break;
            case Call.UnaryGet:
                options.UseGet = true;
                await channel.UnaryAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest(), options, ct);
                break;
            case Call.ServerStream:
                await foreach (var _ in channel.ServerStreamAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest(), options, ct)) { }
                break;
            case Call.ClientStream:
            {
                using var stream = channel.ClientStreamAsync<HelloRequest, HelloResponse>(Procedure, options, ct);
                await stream.SendAsync(new HelloRequest());
                await stream.CloseAndReceiveAsync();
                break;
            }
            case Call.Bidi:
            {
                using var stream = channel.BidiStreamAsync<HelloRequest, HelloResponse>(Procedure, options, ct);
                await foreach (var _ in stream.CompleteAndReadAsync()) { }
                break;
            }
        }
    }

    /// <summary>
    /// The headers of a good response and then silence: a stream stops after its first
    /// message, a unary response before its first byte.
    /// </summary>
    private static HttpResponseMessage Stalled(bool streaming, WhenDisposed whenDisposed)
    {
        var received = streaming ? Enveloped(0x00, new HelloResponse { Message = "a" }.ToByteArray()) : Array.Empty<byte>();
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream(received, whenDisposed)) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(streaming ? "application/connect+proto" : "application/proto");
        return response;
    }

    private static byte[] Enveloped(byte flags, byte[] payload)
    {
        var envelope = new byte[5 + payload.Length];
        envelope[0] = flags;
        envelope[1] = (byte)(payload.Length >> 24);
        envelope[2] = (byte)(payload.Length >> 16);
        envelope[3] = (byte)(payload.Length >> 8);
        envelope[4] = (byte)payload.Length;
        payload.CopyTo(envelope, 5);
        return envelope;
    }

    private sealed class NeverResponds : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    private sealed class Responder(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    /// <summary>
    /// Hands out its bytes and then waits. No token ends the wait; only the disposal of the
    /// stream does.
    /// </summary>
    private sealed class StalledStream(byte[] received, WhenDisposed whenDisposed) : Stream
    {
        private readonly TaskCompletionSource<int> _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _position;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_position == received.Length)
                return new ValueTask<int>(_disposed.Task);
            var n = Math.Min(buffer.Length, received.Length - _position);
            received.AsSpan(_position, n).CopyTo(buffer.Span);
            _position += n;
            return new ValueTask<int>(n);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (whenDisposed == WhenDisposed.Fails)
                _disposed.TrySetException(new IOException("Unable to read data from the transport connection: Operation aborted."));
            else
                _disposed.TrySetResult(0);
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
