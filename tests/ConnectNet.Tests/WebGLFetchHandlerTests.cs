extern alias webgl;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ConnectNet.Client;
using ConnectNet.Tests.Proto;
using Google.Protobuf;
using webgl::ConnectNet.Unity.WebGLStandIn;
using Xunit;
using WebGLFetchHandler = webgl::ConnectNet.Client.WebGLFetchHandler;

namespace ConnectNet.Tests;

/// <summary>
/// <see cref="WebGLFetchHandler"/>, compiled as for a WebGL player, against a stand-in for the
/// browser: the test is the browser and the network. Everything happens on the one thread a
/// WebGL player has.
/// </summary>
public class WebGLFetchHandlerTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly HttpMessageInvoker _invoker = new(new WebGLFetchHandler());

    public WebGLFetchHandlerTests()
    {
        Browser.Requests.Clear();
    }

    private Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct = default)
        => _invoker.SendAsync(request, ct);

    private Task<HttpResponseMessage> Send(CancellationToken ct = default)
        => Send(new HttpRequestMessage(HttpMethod.Post, "http://unity.test/example.GreeterService/SayHello"), ct);

    private static FetchRequest Sent()
    {
        var request = Assert.Single(Browser.Requests);
        Assert.True(request.Sent);
        return request;
    }

    private static Task<int> Read(Stream stream, byte[] buffer, CancellationToken ct = default)
        => stream.ReadAsync(buffer, 0, buffer.Length, ct);

    private static byte[] Bytes(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Envelope(byte flags, byte[] payload)
    {
        var framed = new byte[5 + payload.Length];
        framed[0] = flags;
        framed[1] = (byte)(payload.Length >> 24);
        framed[2] = (byte)(payload.Length >> 16);
        framed[3] = (byte)(payload.Length >> 8);
        framed[4] = (byte)payload.Length;
        payload.CopyTo(framed, 5);
        return framed;
    }

    [Fact]
    public async Task Request_CarriesItsMethodUrlHeadersAndBody()
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "http://unity.test/example.GreeterService/SayHello?a=%7B1%7D")
        {
            Content = new ByteArrayContent(Bytes("request body")),
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/proto");
        message.Content.Headers.ContentEncoding.Add("gzip");
        message.Headers.Add("X-Caller", "unity");
        message.Headers.Add("X-Many", new[] { "one", "two" });

        var response = Send(message);
        var request = Sent();

        Assert.Equal("POST", request.Method);
        Assert.Equal("http://unity.test/example.GreeterService/SayHello?a=%7B1%7D", request.Url);
        Assert.Equal(
            new[] { "X-Caller: unity", "X-Many: one", "X-Many: two", "Content-Type: application/proto", "Content-Encoding: gzip" },
            request.Headers.Select(header => header.Key + ": " + header.Value));
        Assert.Equal(Bytes("request body"), request.Body);
        Assert.Equal(0, request.TimeoutMilliseconds);

        request.Respond(200);
        using var _ = await response.WaitAsync(Patience);
    }

    [Fact]
    public async Task Request_WithoutContent_HasNoBody()
    {
        var response = Send(new HttpRequestMessage(HttpMethod.Get, "http://unity.test/example.GreeterService/SayHello"));
        var request = Sent();

        Assert.Equal("GET", request.Method);
        Assert.Null(request.Body);

        request.Respond(200);
        using var _ = await response.WaitAsync(Patience);
    }

    [Theory]
    [InlineData("v\r\nx-injected: 1")]
    [InlineData("v\nx-injected: 1")]
    [InlineData("v\0rest")]
    public async Task Header_ThatCannotBeSentAsItIs_FailsTheCall_AndNothingIsSent(string value)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "http://unity.test/example.GreeterService/SayHello");
        message.Headers.TryAddWithoutValidation("X-A", value);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Send(message).WaitAsync(Patience));

        Assert.Contains("X-A", failure.Message);
        Assert.DoesNotContain("injected", failure.Message);
        var request = Assert.Single(Browser.Requests);
        Assert.False(request.Sent);
        Assert.True(request.Aborted);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("3000", 3000)]
    [InlineData("2001", 2001)]
    [InlineData("1", 1)]
    [InlineData("0", 1)]
    [InlineData("2147483647", int.MaxValue)]
    [InlineData("2147483648", 0)]
    [InlineData("9223372036854775807", 0)]
    [InlineData("soon", 0)]
    public async Task Request_GivesTheBrowserTheCallsTimeout(string? header, int milliseconds)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "http://unity.test/example.GreeterService/SayHello");
        if (header != null)
        {
            message.Headers.Add("Connect-Timeout-Ms", header);
        }

        var response = Send(message);

        Assert.Equal(milliseconds, Sent().TimeoutMilliseconds);
        Sent().Respond(200);
        using var _ = await response.WaitAsync(Patience);
    }

    [Fact]
    public async Task Response_IsHandedOverWhenItsHeadersArrive_BeforeAnyOfItsBody()
    {
        var pending = Send();
        var request = Sent();
        Assert.False(pending.IsCompleted);

        request.Respond(404, ("content-type", "application/json"), ("x-served-by", "test"));

        Assert.True(pending.IsCompleted);
        using var response = await pending;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("test", response.Headers.GetValues("x-served-by").Single());
        Assert.Equal(0, request.Asked);
    }

    [Fact]
    public async Task Headers_ThatDescribedTheBodyBeforeItWasDecoded_AreLeftOut()
    {
        var pending = Send();
        Sent().Respond(
            200,
            ("content-type", "application/proto"),
            ("content-encoding", "gzip"),
            ("content-length", "59"),
            ("content-language", "en"),
            ("connect-content-encoding", "gzip"));

        using var response = await pending.WaitAsync(Patience);

        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Null(response.Content.Headers.ContentLength);
        Assert.Equal("en", response.Content.Headers.ContentLanguage.Single());
        Assert.Equal("gzip", response.Headers.GetValues("connect-content-encoding").Single());
    }

    [Fact]
    public async Task Body_IsNotAskedForBeforeItIsRead()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var body = await response.Content.ReadAsStreamAsync();

        Assert.Equal(0, request.Asked);

        var read = Read(body, new byte[5]);
        Assert.False(read.IsCompleted);
        Assert.Equal(1, request.Asked);
        Assert.Equal(64 * 1024, request.Most);

        request.Give(Bytes("first"));
        Assert.Equal(5, await read.WaitAsync(Patience));
    }

    [Fact]
    public async Task Body_IsReadOutOfWhatArrived_AndAnEmptyPartIsNotItsEnd()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var body = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[5];

        var read = Read(body, buffer);
        request.Give(Bytes("first and more"));
        Assert.Equal(5, await read.WaitAsync(Patience));
        Assert.Equal("first", Encoding.ASCII.GetString(buffer));
        Assert.Equal(5, await Read(body, buffer).WaitAsync(Patience));
        Assert.Equal(" and ", Encoding.ASCII.GetString(buffer));
        Assert.Equal(4, await Read(body, buffer).WaitAsync(Patience));

        read = Read(body, buffer);
        request.Give(Array.Empty<byte>());
        Assert.False(read.IsCompleted);
        Assert.Equal(1, request.Asked);
        request.Give(Bytes("last"));
        Assert.Equal(4, await read.WaitAsync(Patience));

        read = Read(body, buffer);
        request.Finish();
        Assert.Equal(0, await read.WaitAsync(Patience));
        Assert.Equal(0, await Read(body, buffer).WaitAsync(Patience));
    }

    [Fact]
    public async Task Body_AheadOfItsReader_IsHeldUpToABound_AndTheBrowserIsNotAskedForMore()
    {
        const int bound = 1024 * 1024;
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var body = await response.Content.ReadAsStreamAsync();
        var one = new byte[1];
        var read = Read(body, one);
        request.Give(new byte[] { 0 });
        Assert.Equal(1, await read.WaitAsync(Patience));

        // The reader stays away. The browser is asked while there is room, and no further.
        var given = 0;
        while (request.Asked > 0)
        {
            Assert.InRange(request.Most, 1, 64 * 1024);
            var part = Enumerable.Repeat((byte)(1 + given % 250), Math.Min(request.Most, 50_000)).ToArray();
            given += part.Length;
            request.Give(part);
        }
        Assert.Equal(bound, given);

        // What the reader takes makes room for as much.
        var taken = new byte[100_000];
        Assert.Equal(100_000, await Read(body, taken).WaitAsync(Patience));
        Assert.Equal(1, request.Asked);
        Assert.Equal(64 * 1024, request.Most);
        request.Give(new byte[64 * 1024]);
        Assert.Equal(100_000 - 64 * 1024, request.Most);
        request.Give(new byte[request.Most]);
        Assert.Equal(0, request.Asked);
    }

    [Fact]
    public async Task Body_ArrivesWholeAndInOrder_WhateverItsPartsAndItsReads()
    {
        var random = new Random(7);
        var sent = new byte[3_000_000];
        random.NextBytes(sent);
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var body = await response.Content.ReadAsStreamAsync();

        var received = new MemoryStream();
        var given = 0;
        Task<int>? read = null;
        var buffer = Array.Empty<byte>();
        while (true)
        {
            // The browser hands over some of what it was asked for.
            while (request.Asked > 0 && random.Next(3) != 0)
            {
                if (given == sent.Length)
                {
                    request.Finish();
                }
                else
                {
                    var part = sent.AsSpan(given, Math.Min(random.Next(request.Most + 1), sent.Length - given)).ToArray();
                    given += part.Length;
                    request.Give(part);
                }
            }

            if (read == null)
            {
                buffer = new byte[1 + random.Next(200_000)];
                read = Read(body, buffer);
            }
            if (read.IsCompleted)
            {
                var count = await read;
                read = null;
                if (count == 0)
                {
                    break;
                }
                received.Write(buffer, 0, count);
            }
        }

        Assert.Equal(sent, received.ToArray());
    }

    [Fact]
    public async Task Body_IsNotReadWithoutWaiting()
    {
        var pending = Send();
        Sent().Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var body = await response.Content.ReadAsStreamAsync();

        Assert.Throws<NotSupportedException>(() => body.Read(new byte[1], 0, 1));
    }

    [Fact]
    public async Task Response_DisposedBeforeItsBodyEnded_AbortsTheRequest()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        var response = await pending.WaitAsync(Patience);
        var body = await response.Content.ReadAsStreamAsync();
        var read = Read(body, new byte[10]);

        response.Dispose();

        Assert.True(request.Aborted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => read.WaitAsync(Patience));
    }

    [Fact]
    public async Task Response_DisposedAfterItsBodyEnded_AbortsNothing()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        var response = await pending.WaitAsync(Patience);
        var read = Read(await response.Content.ReadAsStreamAsync(), new byte[10]);
        request.Finish();
        Assert.Equal(0, await read.WaitAsync(Patience));

        response.Dispose();

        Assert.False(request.Aborted);
    }

    [Fact]
    public async Task Cancel_BeforeTheRequest_NeverCreatesIt()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(source.Token).WaitAsync(Patience));

        Assert.Empty(Browser.Requests);
    }

    [Fact]
    public async Task Cancel_BeforeTheResponse_EndsTheCallAndAbortsTheRequest()
    {
        using var source = new CancellationTokenSource();
        var pending = Send(source.Token);
        var request = Sent();

        source.Cancel();

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Patience));
        Assert.Equal(source.Token, canceled.CancellationToken);
        Assert.True(request.Aborted);
    }

    [Fact]
    public async Task Cancel_AfterTheResponse_LeavesTheRequestToItsReader()
    {
        using var source = new CancellationTokenSource();
        var pending = Send(source.Token);
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);

        source.Cancel();

        Assert.False(request.Aborted);
        var buffer = new byte[10];
        var read = Read(await response.Content.ReadAsStreamAsync(), buffer);
        request.Give(Bytes("still"));
        Assert.Equal(5, await read.WaitAsync(Patience));
    }

    [Fact]
    public async Task Read_IsCanceledByItsOwnToken_AndWhatItAskedForIsKeptForTheNext()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var body = await response.Content.ReadAsStreamAsync();
        using var source = new CancellationTokenSource();
        var buffer = new byte[10];
        var read = Read(body, buffer, source.Token);

        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Patience));
        Assert.False(request.Aborted);

        // The browser still owes the part: the next read waits for it and asks for no other.
        var next = Read(body, buffer);
        Assert.Equal(1, request.Asked);
        request.Give(Bytes("kept"));
        Assert.Equal(4, await next.WaitAsync(Patience));
    }

    [Fact]
    public async Task Failure_BeforeTheResponse_FailsTheCall()
    {
        var pending = Send();

        Sent().Fail("TypeError: Failed to fetch");

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => pending.WaitAsync(Patience));
        Assert.Contains("Failed to fetch", failure.Message);
    }

    [Fact]
    public async Task Failure_DuringTheBody_FailsTheNextRead_AndWhatWasHeldIsLetGo()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var body = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[3];
        var read = Read(body, buffer);
        request.Give(Bytes("abcde"));
        Assert.Equal(3, await read.WaitAsync(Patience));

        request.Fail("TypeError: network error");

        await Assert.ThrowsAsync<HttpRequestException>(() => Read(body, buffer).WaitAsync(Patience));
        await Assert.ThrowsAsync<HttpRequestException>(() => Read(body, buffer).WaitAsync(Patience));
    }

    [Fact]
    public async Task Failure_WhileAReadWaits_FailsThatRead()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var read = Read(await response.Content.ReadAsStreamAsync(), new byte[3]);

        request.Fail("TypeError: network error");

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => read.WaitAsync(Patience));
        Assert.Contains("network error", failure.Message);
    }

    [Fact]
    public async Task Timeout_BeforeTheResponse_EndsTheCallAsATimeout()
    {
        var pending = Send();

        Sent().TimeOut();

        var canceled = await Assert.ThrowsAsync<TaskCanceledException>(() => pending.WaitAsync(Patience));
        Assert.IsType<TimeoutException>(canceled.InnerException);
    }

    [Fact]
    public async Task Timeout_DuringTheBody_EndsTheReadAsATimeout()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var read = Read(await response.Content.ReadAsStreamAsync(), new byte[10]);

        // The browser's timer does not wait for a part to be asked for.
        request.TimeOut();

        var canceled = await Assert.ThrowsAsync<TaskCanceledException>(() => read.WaitAsync(Patience));
        Assert.IsType<TimeoutException>(canceled.InnerException);
    }

    [Fact]
    public async Task Timeout_WithSomeOfTheBodyHeld_EndsTheNextRead_NotTheOneAfterWhatWasHeld()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        using var response = await pending.WaitAsync(Patience);
        var body = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[3];
        var read = Read(body, buffer);
        request.Give(Bytes("abcde"));
        Assert.Equal(3, await read.WaitAsync(Patience));

        request.TimeOut();

        var canceled = await Assert.ThrowsAsync<TaskCanceledException>(() => Read(body, buffer).WaitAsync(Patience));
        Assert.IsType<TimeoutException>(canceled.InnerException);
    }

    // --- Through a channel: what the handler is for. ---

    private static GreeterServiceClient Client(int maxResponseBytes = 4 * 1024 * 1024)
        => new(ConnectChannel.ForAddress("http://unity.test", new ConnectChannelOptions
        {
            HttpHandler = new WebGLFetchHandler(),
            MaxResponseBytes = maxResponseBytes,
        }));

    [Fact]
    public async Task Unary_ReturnsTheResponse()
    {
        var call = Client().SayHelloAsync(new HelloRequest { Name = "unity" });
        var request = Sent();
        Assert.Equal("unity", HelloRequest.Parser.ParseFrom(request.Body).Name);

        request.Respond(200, ("content-type", "application/proto"));
        request.Give(new HelloResponse { Message = "hello unity" }.ToByteArray());
        request.Finish();

        Assert.Equal("hello unity", (await call.WaitAsync(Patience)).Message);
        Assert.False(request.Aborted);
    }

    [Fact]
    public async Task Unary_ResponseOverTheLimit_IsRefusedWhileItArrives()
    {
        var call = Client(maxResponseBytes: 1024).SayHelloAsync(new HelloRequest { Name = "unity" });
        var request = Sent();

        request.Respond(200, ("content-type", "application/proto"));
        request.Give(new byte[1000]);
        Assert.False(call.IsCompleted);
        request.Give(new byte[1000]);

        // The response has not ended: the call does not wait for the rest of it.
        var refused = await Assert.ThrowsAsync<ConnectException>(() => call.WaitAsync(Patience));
        Assert.Equal(ConnectCode.ResourceExhausted, refused.Code);
        Assert.True(request.Aborted);
    }

    [Fact]
    public async Task Unary_EndedByTheBrowsersTimer_IsADeadlineExceeded_WhateverTheClockSays()
    {
        // The call has an hour by its own clock. The browser's timer is the one that counts.
        var call = Client().SayHelloAsync(new HelloRequest { Name = "unity" }, new CallOptions { Timeout = TimeSpan.FromHours(1) });
        var request = Sent();
        Assert.InRange(request.TimeoutMilliseconds, 3_590_000, 3_600_000);

        request.TimeOut();

        var ended = await Assert.ThrowsAsync<ConnectException>(() => call.WaitAsync(Patience));
        Assert.Equal(ConnectCode.DeadlineExceeded, ended.Code);
    }

    [Fact]
    public async Task ServerStream_YieldsEachMessageAsItArrives_AndEndsAtTheBrowsersTimer()
    {
        var messages = Client()
            .SayHelloStreamAsync(new HelloRequest { Name = "unity" }, new CallOptions { Timeout = TimeSpan.FromHours(1) })
            .GetAsyncEnumerator();
        var first = messages.MoveNextAsync().AsTask();
        var request = Sent();

        request.Respond(200, ("content-type", "application/connect+proto"));
        request.Give(Envelope(0, new HelloResponse { Message = "one" }.ToByteArray()));
        Assert.True(await first.WaitAsync(Patience));
        Assert.Equal("one", messages.Current.Message);

        var second = messages.MoveNextAsync().AsTask();
        Assert.False(second.IsCompleted);
        request.Give(Envelope(0, new HelloResponse { Message = "two" }.ToByteArray()));
        Assert.True(await second.WaitAsync(Patience));
        Assert.Equal("two", messages.Current.Message);

        var third = messages.MoveNextAsync().AsTask();
        request.TimeOut();
        var ended = await Assert.ThrowsAsync<ConnectException>(() => third.WaitAsync(Patience));
        Assert.Equal(ConnectCode.DeadlineExceeded, ended.Code);
        await messages.DisposeAsync();
    }

    [Fact]
    public async Task ServerStream_ThatEnds_EndsTheEnumeration()
    {
        var messages = Client().SayHelloStreamAsync(new HelloRequest { Name = "unity" }).GetAsyncEnumerator();
        var first = messages.MoveNextAsync().AsTask();
        var request = Sent();
        request.Respond(200, ("content-type", "application/connect+proto"));
        request.Give(Envelope(0, new HelloResponse { Message = "one" }.ToByteArray()));
        Assert.True(await first.WaitAsync(Patience));

        var end = messages.MoveNextAsync().AsTask();
        request.Give(Envelope(2, Bytes("{}")));
        if (!end.IsCompleted)
        {
            request.Finish();
        }

        Assert.False(await end.WaitAsync(Patience));
        await messages.DisposeAsync();
    }

    [Fact]
    public async Task ClientStream_IsHeldUntilItCloses_AndSentWhole()
    {
        using var call = Client().CollectHellosAsync();
        await call.SendAsync(new HelloRequest { Name = "one" });
        await call.SendAsync(new HelloRequest { Name = "two" });
        Assert.Empty(Browser.Requests);

        var response = call.CloseAndReceiveAsync();
        var request = Sent();
        Assert.Equal(
            Envelope(0, new HelloRequest { Name = "one" }.ToByteArray()).Concat(Envelope(0, new HelloRequest { Name = "two" }.ToByteArray())).ToArray(),
            request.Body);

        request.Respond(200, ("content-type", "application/connect+proto"));
        request.Give(Envelope(0, new HelloResponse { Message = "both" }.ToByteArray()));
        request.Give(Envelope(2, Bytes("{}")));
        if (request.Asked > 0)
        {
            request.Finish();
        }
        Assert.Equal("both", (await response.WaitAsync(Patience)).Message);
    }

    [Fact]
    public async Task ServerStream_LeftBeforeItsEnd_AbortsTheRequest()
    {
        var messages = Client().SayHelloStreamAsync(new HelloRequest { Name = "unity" }).GetAsyncEnumerator();
        var first = messages.MoveNextAsync().AsTask();
        var request = Sent();
        request.Respond(200, ("content-type", "application/connect+proto"));
        request.Give(Envelope(0, new HelloResponse { Message = "one" }.ToByteArray()));
        Assert.True(await first.WaitAsync(Patience));

        await messages.DisposeAsync();

        Assert.True(request.Aborted);
    }
}
