using System;
using System.Collections.Generic;
using System.IO;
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
/// A response that is broken, or a connection that ends part way through one, fails the call
/// with a <see cref="ConnectException"/>, whichever kind of call it is: the peer does not get
/// to choose the exception type a caller has to catch.
/// </summary>
public class ClientBrokenResponseTests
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

    public enum Broken
    {
        /// <summary>A message that ends before the field it announces.</summary>
        TruncatedMessage,
        /// <summary>A message marked as compressed that is not gzip.</summary>
        CorruptCompression,
        /// <summary>The connection fails while the body is read.</summary>
        ConnectionReset,
        /// <summary>The connection fails while the body of an error response is read.</summary>
        ConnectionResetInAnError,
        /// <summary>A stream that ends inside the message its envelope announces.</summary>
        TruncatedEnvelope,
        /// <summary>A stream that ends after a message, without its end-of-stream envelope.</summary>
        NoEndOfStream,
    }

    private static readonly byte[] TruncatedMessage = { 0x0A, 0x05, (byte)'a' };
    private static readonly byte[] NotGzip = { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C };

    public static TheoryData<Call, Broken, ConnectCode> Cases()
    {
        var cases = new TheoryData<Call, Broken, ConnectCode>();
        foreach (var call in Enum.GetValues<Call>())
        {
            cases.Add(call, Broken.TruncatedMessage, ConnectCode.InvalidArgument);
            cases.Add(call, Broken.CorruptCompression, ConnectCode.InvalidArgument);
            cases.Add(call, Broken.ConnectionReset, ConnectCode.Unavailable);
            cases.Add(call, Broken.ConnectionResetInAnError, ConnectCode.Unavailable);
            if (call >= Call.ServerStream)
            {
                cases.Add(call, Broken.TruncatedEnvelope, ConnectCode.Internal);
                cases.Add(call, Broken.NoEndOfStream, ConnectCode.Internal);
            }
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task BrokenResponse_FailsTheCallWithAConnectException(Call call, Broken broken, ConnectCode code)
    {
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions
        {
            HttpHandler = new Responder(_ => Response(streaming: call >= Call.ServerStream, broken)),
        });

        var ex = await Assert.ThrowsAsync<ConnectException>(() => RunAsync(channel, call).WaitAsync(Patience));

        Assert.Equal(code, ex.Code);
    }

    [Theory]
    [InlineData(Call.Unary)]
    [InlineData(Call.UnaryGet)]
    [InlineData(Call.ServerStream)]
    [InlineData(Call.ClientStream)]
    [InlineData(Call.Bidi)]
    public async Task MessageThatIsNotJson_FailsTheCallWithAConnectException(Call call)
    {
        var streaming = call >= Call.ServerStream;
        using var channel = ConnectChannel.ForAddress("https://example.com", new ConnectChannelOptions
        {
            Codec = new JsonCodec(),
            HttpHandler = new Responder(_ =>
            {
                var message = Encoding.UTF8.GetBytes("{\"message\":");
                return Respond(streaming ? Enveloped(0x00, message) : message, streaming ? "application/connect+json" : "application/json");
            }),
        });

        var ex = await Assert.ThrowsAsync<ConnectException>(() => RunAsync(channel, call).WaitAsync(Patience));

        Assert.Equal(ConnectCode.InvalidArgument, ex.Code);
    }

    private static async Task RunAsync(ConnectChannel channel, Call call)
    {
        switch (call)
        {
            case Call.Unary:
                await channel.UnaryAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest());
                break;
            case Call.UnaryGet:
                await channel.UnaryAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest(), new CallOptions { UseGet = true });
                break;
            case Call.ServerStream:
                await foreach (var _ in channel.ServerStreamAsync<HelloRequest, HelloResponse>(Procedure, new HelloRequest())) { }
                break;
            case Call.ClientStream:
            {
                using var stream = channel.ClientStreamAsync<HelloRequest, HelloResponse>(Procedure);
                await stream.SendAsync(new HelloRequest());
                await stream.CloseAndReceiveAsync();
                break;
            }
            case Call.Bidi:
            {
                using var stream = channel.BidiStreamAsync<HelloRequest, HelloResponse>(Procedure);
                await foreach (var _ in stream.CompleteAndReadAsync()) { }
                break;
            }
        }
    }

    private static HttpResponseMessage Response(bool streaming, Broken broken)
    {
        var contentType = streaming ? "application/connect+proto" : "application/proto";
        switch (broken)
        {
            case Broken.TruncatedMessage:
                return Respond(streaming ? Enveloped(0x00, TruncatedMessage) : TruncatedMessage, contentType);

            case Broken.CorruptCompression:
            {
                var response = Respond(streaming ? Enveloped(Envelope.FlagCompressed, NotGzip) : NotGzip, contentType);
                if (streaming)
                    response.Headers.TryAddWithoutValidation("Connect-Content-Encoding", "gzip");
                else
                    response.Content.Headers.ContentEncoding.Add("gzip");
                return response;
            }

            case Broken.ConnectionResetInAnError:
            {
                var response = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StreamContent(new ResetStream(new byte[] { (byte)'{' })) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return response;
            }

            case Broken.TruncatedEnvelope:
                return Respond(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x64, 0x0A, 0x01, (byte)'a' }, contentType);

            case Broken.NoEndOfStream:
                return Respond(Enveloped(0x00, new HelloResponse { Message = "a" }.ToByteArray()), contentType);

            default:
            {
                // One whole message arrives before the connection fails.
                var received = streaming ? Enveloped(0x00, new HelloResponse { Message = "a" }.ToByteArray()) : new byte[] { 0x0A };
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ResetStream(received)) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                return response;
            }
        }
    }

    private static HttpResponseMessage Respond(byte[] body, string contentType)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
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

    private sealed class Responder(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    /// <summary>Hands out its bytes, then fails as a connection that was reset does.</summary>
    private sealed class ResetStream(byte[] received) : Stream
    {
        private int _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position == received.Length)
                throw new IOException("Connection reset by peer");
            var n = Math.Min(count, received.Length - _position);
            Array.Copy(received, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            try
            {
                return Task.FromResult(Read(buffer, offset, count));
            }
            catch (IOException ex)
            {
                return Task.FromException<int>(ex);
            }
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_position == received.Length)
                return ValueTask.FromException<int>(new IOException("Connection reset by peer"));
            var n = Math.Min(buffer.Length, received.Length - _position);
            received.AsSpan(_position, n).CopyTo(buffer.Span);
            _position += n;
            return new ValueTask<int>(n);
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
