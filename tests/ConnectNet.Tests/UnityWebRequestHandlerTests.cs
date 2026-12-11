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
using ConnectNet.Client;
using ConnectNet.Tests.Proto;
using ConnectNet.Unity.StandIn;
using Google.Protobuf;
using UnityEngine;
using UnityEngine.Networking;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// <see cref="UnityWebRequestHandler"/> against stand-ins for UnityEngine: the test is the
/// engine's main loop and the network.
/// </summary>
public class UnityWebRequestHandlerTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly Engine _engine = new();
    private readonly UnityWebRequestHandler _handler = new();
    private readonly HttpMessageInvoker _invoker;

    public UnityWebRequestHandlerTests()
    {
        _invoker = new HttpMessageInvoker(_handler);
    }

    private Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct = default)
        => _engine.Run(() => _invoker.SendAsync(request, ct));

    private Task<HttpResponseMessage> Send(CancellationToken ct = default)
        => Send(new HttpRequestMessage(HttpMethod.Post, "http://unity.test/example.GreeterService/SayHello"), ct);

    /// <summary>The request, once the main thread has started it.</summary>
    private UnityWebRequest Sent()
    {
        _engine.Frame();
        return Assert.Single(_engine.Requests);
    }

    private static async Task<byte[]> Read(Stream stream, int count, CancellationToken ct = default)
    {
        var buffer = new byte[count];
        var read = await stream.ReadAsync(buffer, 0, count, ct).WaitAsync(Patience);
        return buffer.AsSpan(0, read).ToArray();
    }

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
        var message = new HttpRequestMessage(HttpMethod.Post, "http://unity.test/example.GreeterService/SayHello")
        {
            Content = new ByteArrayContent(Bytes("request body")),
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/proto");
        message.Content.Headers.ContentEncoding.Add("gzip");
        message.Headers.Add("X-Caller", "unity");

        var response = Send(message);
        var request = Sent();

        Assert.Equal("POST", request.Method);
        Assert.Equal("http://unity.test/example.GreeterService/SayHello", request.Url);
        Assert.Equal("unity", request.RequestHeaders["X-Caller"]);
        Assert.Equal("application/proto", request.RequestHeaders["Content-Type"]);
        Assert.Equal("gzip", request.RequestHeaders["Content-Encoding"]);
        Assert.Equal(Bytes("request body"), request.Uploaded);
        Assert.Equal(0, request.RedirectLimit);

        request.Respond(200);
        request.Finish();
        using var _ = await response.WaitAsync(Patience);
    }

    [Fact]
    public async Task Response_IsHandedOverWhenItsBodyStarts_AndReadWhileItArrives()
    {
        var pending = Send();
        var request = Sent();

        request.Respond(200, ("Content-Type", "application/connect+proto"));
        Assert.False(pending.IsCompleted);

        request.Deliver(Bytes("first"));
        using var response = await pending.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/connect+proto", response.Content.Headers.ContentType?.MediaType);

        using var body = await response.Content.ReadAsStreamAsync();
        Assert.Equal(Bytes("first"), await Read(body, 100));

        // Nothing more has arrived: the read waits for it.
        var next = Read(body, 100);
        Assert.False(next.IsCompleted);
        request.Deliver(Bytes("second"));
        Assert.Equal(Bytes("second"), await next);

        request.Finish();
        Assert.Empty(await Read(body, 100));
        Assert.True(request.Disposed);
        Assert.False(request.Aborted);
    }

    [Fact]
    public async Task Response_WithoutABody_IsHandedOverWhenItEnds()
    {
        var pending = Send();
        var request = Sent();

        request.Respond(204, ("X-Reply", "none"));
        Assert.False(pending.IsCompleted);
        request.Finish();

        using var response = await pending.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("none", response.Headers.GetValues("X-Reply").Single());
        using var body = await response.Content.ReadAsStreamAsync();
        Assert.Empty(await Read(body, 100));
    }

    [Fact]
    public async Task Response_ThatIsAnHttpError_IsAResponse()
    {
        var pending = Send();
        var request = Sent();

        request.Respond(500, ("Content-Type", "application/json"));
        request.Deliver(Bytes("{\"code\":\"internal\"}"));
        request.Finish();

        using var response = await pending.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("{\"code\":\"internal\"}", await response.Content.ReadAsStringAsync().WaitAsync(Patience));
    }

    [Fact]
    public async Task Redirect_ThatIsRefused_IsTheRedirectResponse()
    {
        var pending = Send();
        var request = Sent();

        request.Respond(307, ("Location", "http://elsewhere.test/"));
        request.Break("Redirect limit exceeded");

        using var response = await pending.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal("http://elsewhere.test/", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Headers_ThatDescribedTheBodyBeforeItWasDecoded_AreLeftOut()
    {
        var pending = Send();
        var request = Sent();

        request.Respond(
            200,
            ("Content-Type", "application/proto"),
            ("Content-Encoding", "gzip"),
            ("Content-Length", "23"),
            ("X-Reply", "kept"));
        request.Deliver(Bytes("a body that was decoded by the engine"));
        request.Finish();

        using var response = await pending.WaitAsync(Patience);
        Assert.Equal("application/proto", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Null(response.Content.Headers.ContentLength);
        Assert.Equal("kept", response.Headers.GetValues("X-Reply").Single());
        Assert.Equal("a body that was decoded by the engine", await response.Content.ReadAsStringAsync().WaitAsync(Patience));
    }

    [Fact]
    public async Task Body_ArrivesWholeAndInOrder_WhateverItsParts()
    {
        var random = new Random(1);
        var sent = new byte[1024 * 1024];
        random.NextBytes(sent);

        var pending = Send();
        var request = Sent();
        request.Respond(200);

        // The reader starts with the first part and runs beside the rest.
        Task<byte[]>? reading = null;
        for (var offset = 0; offset < sent.Length;)
        {
            var length = Math.Min(random.Next(1, 50_000), sent.Length - offset);
            request.Deliver(sent.AsSpan(offset, length).ToArray());
            offset += length;
            reading ??= ReadToEnd(await pending.WaitAsync(Patience));
        }
        request.Finish();

        Assert.Equal(sent, await reading!.WaitAsync(Patience));

        static async Task<byte[]> ReadToEnd(HttpResponseMessage response)
        {
            using (response)
            {
                using var body = await response.Content.ReadAsStreamAsync();
                using var received = new MemoryStream();
                var buffer = new byte[7919];
                int read;
                while ((read = await body.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    received.Write(buffer, 0, read);
                }
                return received.ToArray();
            }
        }
    }

    [Fact]
    public async Task Body_FurtherAheadOfItsReaderThanTheBound_FailsAndAbortsTheRequest()
    {
        _handler.MaxBufferedBytes = 1000;
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        request.Deliver(new byte[600]);
        using var response = await pending.WaitAsync(Patience);
        using var body = await response.Content.ReadAsStreamAsync();
        Assert.False(request.Aborted);

        // Nobody has read the first part when the second arrives.
        request.Deliver(new byte[600]);

        Assert.True(request.Aborted);
        var failure = await Assert.ThrowsAsync<ConnectException>(() => Read(body, 100));
        Assert.Equal(ConnectCode.ResourceExhausted, failure.Code);
        _engine.Frame();
        Assert.True(request.Disposed);
    }

    [Fact]
    public async Task Body_ReadAsItArrives_IsNotHeldToTheBound()
    {
        _handler.MaxBufferedBytes = 1000;
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        request.Deliver(new byte[600]);
        using var response = await pending.WaitAsync(Patience);
        using var body = await response.Content.ReadAsStreamAsync();

        var total = 0;
        for (var part = 0; part < 50; part++)
        {
            total += (await Read(body, 1000)).Length;
            request.Deliver(new byte[1000]);
        }
        request.Finish();
        int read;
        while ((read = (await Read(body, 1000)).Length) > 0)
        {
            total += read;
        }

        Assert.Equal(600 + 50 * 1000, total);
        Assert.False(request.Aborted);
    }

    [Fact]
    public async Task Response_DisposedBeforeItsBodyEnded_AbortsTheRequest()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        request.Deliver(Bytes("the start of a body that never ends"));

        var response = await pending.WaitAsync(Patience);
        response.Dispose();

        // The request belongs to the main thread, which ends it on its next turn.
        Assert.False(request.Aborted);
        _engine.Frame();
        Assert.True(request.Aborted);
        Assert.True(request.Disposed);
    }

    [Fact]
    public async Task Response_DisposedAfterItsBodyEnded_AbortsNothing()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        request.Deliver(Bytes("all of it"));
        request.Finish();

        var response = await pending.WaitAsync(Patience);
        response.Dispose();
        _engine.Frame();

        Assert.False(request.Aborted);
        Assert.True(request.Disposed);
    }

    [Fact]
    public async Task Cancel_BeforeTheRequestStarted_NeverSendsIt()
    {
        using var cts = new CancellationTokenSource();
        var pending = Send(cts.Token);

        cts.Cancel();
        _engine.Frame();
        _engine.Frame();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Patience));
        Assert.Empty(_engine.Requests);
    }

    [Fact]
    public async Task Cancel_BeforeTheResponse_EndsTheCallAndAbortsTheRequest()
    {
        using var cts = new CancellationTokenSource();
        var pending = Send(cts.Token);
        var request = Sent();
        request.Respond(200);

        // From a thread that is not the main thread, as a timer's would be.
        cts.Cancel();
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Patience));
        Assert.Equal(cts.Token, canceled.CancellationToken);

        Assert.False(request.Aborted);
        _engine.Frame();
        Assert.True(request.Aborted);
        Assert.True(request.Disposed);
    }

    [Fact]
    public async Task Cancel_AfterTheResponse_LeavesTheRequestToItsReader()
    {
        using var cts = new CancellationTokenSource();
        var pending = Send(cts.Token);
        var request = Sent();
        request.Respond(200);
        request.Deliver(Bytes("first"));
        using var response = await pending.WaitAsync(Patience);

        cts.Cancel();
        _engine.Frame();
        Assert.False(request.Aborted);

        using var body = await response.Content.ReadAsStreamAsync();
        request.Deliver(Bytes("second"));
        Assert.Equal(Bytes("firstsecond"), await Read(body, 100));
    }

    [Fact]
    public async Task Read_IsCanceledByItsOwnToken()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        request.Deliver(Bytes("first"));
        using var response = await pending.WaitAsync(Patience);
        using var body = await response.Content.ReadAsStreamAsync();
        Assert.Equal(Bytes("first"), await Read(body, 100));

        using var cts = new CancellationTokenSource();
        var waiting = Read(body, 100, cts.Token);
        Assert.False(waiting.IsCompleted);
        cts.Cancel();
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(cts.Token, canceled.CancellationToken);

        // The body is still there for the next read.
        request.Deliver(Bytes("second"));
        Assert.Equal(Bytes("second"), await Read(body, 100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(body, 100, cts.Token));
    }

    [Fact]
    public async Task Failure_BeforeTheResponse_FailsTheCall()
    {
        var pending = Send();
        var request = Sent();

        request.Break("Cannot connect to destination host");

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => pending.WaitAsync(Patience));
        Assert.Contains("Cannot connect to destination host", failure.Message);
        Assert.True(request.Disposed);
    }

    [Fact]
    public async Task Failure_DuringTheBody_FailsTheReadAfterWhatArrived()
    {
        var pending = Send();
        var request = Sent();
        request.Respond(200);
        request.Deliver(Bytes("what arrived"));
        using var response = await pending.WaitAsync(Patience);
        using var body = await response.Content.ReadAsStreamAsync();

        request.Break("Connection lost");

        Assert.Equal(Bytes("what arrived"), await Read(body, 100));
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => Read(body, 100));
        Assert.Contains("Connection lost", failure.Message);
        Assert.True(request.Disposed);
    }

    // --- The call's deadline, which UnityWebRequest keeps where no timer of the runtime fires. ---

    private Task<HttpResponseMessage> SendWithTimeout(string? milliseconds)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "http://unity.test/example.GreeterService/SayHello");
        if (milliseconds != null)
        {
            message.Headers.Add("Connect-Timeout-Ms", milliseconds);
        }
        return Send(message);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("3000", 3)]
    [InlineData("2001", 3)]
    [InlineData("1", 1)]
    [InlineData("60000", 60)]
    [InlineData("0", 1)]
    [InlineData("9223372036854775807", int.MaxValue)]
    [InlineData("soon", 0)]
    public async Task Request_InAWebGLPlayer_GivesUnityWebRequestTheCallsTimeoutInWholeSeconds(string? header, int seconds)
    {
        _engine.Platform = RuntimePlatform.WebGLPlayer;
        var pending = SendWithTimeout(header);
        var request = Sent();

        Assert.Equal(seconds, request.Timeout);

        request.Respond(200);
        request.Finish();
        using var _ = await pending.WaitAsync(Patience);
    }

    [Fact]
    public async Task Request_InAnotherPlayer_LeavesTheTimeoutToTheCall()
    {
        var pending = SendWithTimeout("3000");
        var request = Sent();

        Assert.Equal(0, request.Timeout);

        request.Respond(200);
        request.Finish();
        using var _ = await pending.WaitAsync(Patience);
    }

    // --- Through a channel: what the handler is for. ---

    private GreeterServiceClient Client(int maxResponseBytes = 4 * 1024 * 1024)
        => new(ConnectChannel.ForAddress("http://unity.test", new ConnectChannelOptions
        {
            HttpHandler = new UnityWebRequestHandler(),
            MaxResponseBytes = maxResponseBytes,
        }));

    [Fact]
    public async Task Unary_ReturnsTheResponse()
    {
        var call = _engine.Run(() => Client().SayHelloAsync(new HelloRequest { Name = "unity" }));
        var request = Sent();
        Assert.Equal("unity", HelloRequest.Parser.ParseFrom(request.Uploaded).Name);

        request.Respond(200, ("Content-Type", "application/proto"));
        request.Deliver(new HelloResponse { Message = "hello unity" }.ToByteArray());
        request.Finish();

        Assert.Equal("hello unity", (await call.WaitAsync(Patience)).Message);
        Assert.False(request.Aborted);
    }

    [Fact]
    public async Task Unary_ResponseOverTheLimit_IsRefusedWhileItArrives()
    {
        var call = _engine.Run(() => Client(maxResponseBytes: 1024).SayHelloAsync(new HelloRequest { Name = "unity" }));
        var request = Sent();

        request.Respond(200, ("Content-Type", "application/proto"));
        request.Deliver(new byte[1000]);
        Assert.False(call.IsCompleted);
        request.Deliver(new byte[1000]);

        // The response has not ended: the call does not wait for the rest of it.
        var refused = await Assert.ThrowsAsync<ConnectException>(() => call.WaitAsync(Patience));
        Assert.Equal(ConnectCode.ResourceExhausted, refused.Code);
        _engine.Frame();
        Assert.True(request.Aborted);
        Assert.True(request.Disposed);
    }

    [Fact]
    public async Task ServerStream_YieldsEachMessageAsItArrives()
    {
        var messages = Client().SayHelloStreamAsync(new HelloRequest { Name = "unity" }).GetAsyncEnumerator();
        var first = _engine.Run(() => messages.MoveNextAsync().AsTask());
        var request = Sent();

        request.Respond(200, ("Content-Type", "application/connect+proto"));
        request.Deliver(Envelope(0, new HelloResponse { Message = "one" }.ToByteArray()));
        Assert.True(await first.WaitAsync(Patience));
        Assert.Equal("one", messages.Current.Message);

        var second = messages.MoveNextAsync().AsTask();
        Assert.False(second.IsCompleted);
        request.Deliver(Envelope(0, new HelloResponse { Message = "two" }.ToByteArray()));
        Assert.True(await second.WaitAsync(Patience));
        Assert.Equal("two", messages.Current.Message);

        request.Deliver(Envelope(2, Bytes("{}")));
        request.Finish();
        Assert.False(await messages.MoveNextAsync().AsTask().WaitAsync(Patience));
        await messages.DisposeAsync();
        Assert.False(request.Aborted);
    }

    [Fact]
    public async Task ClientStream_IsHeldUntilItCloses_AndSentWhole()
    {
        var call = _engine.Run(() => Client().CollectHellosAsync());
        await _engine.Run(() => call.SendAsync(new HelloRequest { Name = "one" }));
        await _engine.Run(() => call.SendAsync(new HelloRequest { Name = "two" }));
        _engine.Frame();
        Assert.Empty(_engine.Requests);

        var response = _engine.Run(() => call.CloseAndReceiveAsync());
        var request = Sent();
        Assert.Equal(
            Envelope(0, new HelloRequest { Name = "one" }.ToByteArray()).Concat(Envelope(0, new HelloRequest { Name = "two" }.ToByteArray())).ToArray(),
            request.Uploaded);

        request.Respond(200, ("Content-Type", "application/connect+proto"));
        request.Deliver(Envelope(0, new HelloResponse { Message = "both" }.ToByteArray()));
        request.Deliver(Envelope(2, Bytes("{}")));
        request.Finish();
        Assert.Equal("both", (await response.WaitAsync(Patience)).Message);
        call.Dispose();
    }

    [Fact]
    public async Task ServerStream_LeftBeforeItsEnd_AbortsTheRequest()
    {
        var messages = Client().SayHelloStreamAsync(new HelloRequest { Name = "unity" }).GetAsyncEnumerator();
        var first = _engine.Run(() => messages.MoveNextAsync().AsTask());
        var request = Sent();
        request.Respond(200, ("Content-Type", "application/connect+proto"));
        request.Deliver(Envelope(0, new HelloResponse { Message = "one" }.ToByteArray()));
        Assert.True(await first.WaitAsync(Patience));

        await messages.DisposeAsync();
        _engine.Frame();

        Assert.True(request.Aborted);
        Assert.True(request.Disposed);
    }
}
