using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ConnectNet.Pooling;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;

namespace ConnectNet.Server;

/// <summary>
/// Accepts the WebSocket handshake of a Connect RPC. Everything that concerns the connection
/// is checked here and refused with a plain HTTP status, before the upgrade, so that a page
/// on another origin can read nothing. What concerns the RPC is answered in-band by
/// <see cref="ConnectWebSocketServerCall"/>.
/// </summary>
internal static class ConnectWebSocketHandler
{
    /// <summary>
    /// A GET with these upgrade headers is a WebSocket handshake, never a unary GET request.
    /// </summary>
    internal static bool IsHandshake(HttpRequest request)
        => HttpMethods.IsGet(request.Method)
            && HasToken(request.Headers.Connection, "upgrade")
            && HasToken(request.Headers.Upgrade, "websocket");

    internal static async Task HandleAsync(HttpContext httpContext, ConnectMethodDescriptor method, Func<object> service)
    {
        var request = httpContext.Request;
        var response = httpContext.Response;
        var options = httpContext.RequestServices.GetRequiredService<ConnectServerOptions>();
        var registry = httpContext.RequestServices.GetRequiredService<ConnectCodecRegistry>();

        // A cache must not keep a refused handshake for the procedure's URL.
        response.Headers.CacheControl = "no-store";

        var codec = NegotiateCodec(request.Headers.SecWebSocketProtocol, registry, out var subprotocol);
        if (codec == null)
        {
            await RefuseAsync(response, StatusCodes.Status400BadRequest, "no supported Connect subprotocol offered");
            return;
        }
        if (!IsAllowedOrigin(request, options.WebSocket.AllowedOrigins))
        {
            await RefuseAsync(response, StatusCodes.Status403Forbidden, "request Origin is not allowed");
            return;
        }
        if (!httpContext.WebSockets.IsWebSocketRequest)
        {
            await RefuseAsync(response, StatusCodes.Status400BadRequest, "not a WebSocket handshake");
            return;
        }

        // The deadline travels in the query string: a browser cannot set a handshake header.
        ConnectServerProtocol.TryReadTimeout(
            request.Query[ConnectWebSocket.TimeoutQueryParameter], out var timeoutMs, out var timeoutError);

        using var socket = await httpContext.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            SubProtocol = subprotocol,
            KeepAliveInterval = options.WebSocket.KeepAliveInterval,
        });

        var stopping = httpContext.RequestServices.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? default;
        var call = new ConnectWebSocketServerCall(httpContext, socket, codec, method, options);
        await call.RunAsync(service, timeoutMs, timeoutError, stopping);
    }

    private static Task RefuseAsync(HttpResponse response, int status, string reason)
    {
        response.StatusCode = status;
        response.ContentType = "text/plain";
        return response.WriteAsync(reason);
    }

    /// <summary>
    /// Selects the first offered <c>connectrpc.1+codec</c> token whose codec is registered.
    /// Tokens are case-sensitive, and tokens that are not recognized are skipped.
    /// </summary>
    internal static ICodec? NegotiateCodec(StringValues offered, ConnectCodecRegistry registry, out string? subprotocol)
    {
        foreach (var value in offered)
        {
            if (value == null)
                continue;
            foreach (var part in value.Split(','))
            {
                var token = part.Trim();
                if (!token.StartsWith(ConnectWebSocket.SubprotocolPrefix, StringComparison.Ordinal))
                    continue;
                var name = token.Substring(ConnectWebSocket.SubprotocolPrefix.Length);
                var codec = registry.Get(name);
                if (codec != null && codec.Name == name)
                {
                    subprotocol = token;
                    return codec;
                }
            }
        }
        subprotocol = null;
        return null;
    }

    /// <summary>
    /// Same-origin compares the host and port of the Origin header, as written, with the Host
    /// header. The scheme is left out of that comparison because a TLS-terminating proxy hides
    /// it; on a TLS connection, where it is known, the origin must be https.
    /// </summary>
    internal static bool IsAllowedOrigin(HttpRequest request, ISet<string> allowedOrigins)
    {
        var origins = request.Headers.Origin;
        if (origins.Count == 0)
            return true;
        if (origins.Count != 1 || string.IsNullOrEmpty(origins[0]))
            return false;

        var origin = origins[0]!;
        if (allowedOrigins.Contains(origin))
            return true;

        var separator = origin.IndexOf("://", StringComparison.Ordinal);
        if (separator <= 0)
            return false;
        if (request.IsHttps && !origin.AsSpan(0, separator).Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;
        return origin.AsSpan(separator + 3).Equals(request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasToken(StringValues header, string token)
    {
        foreach (var value in header)
        {
            if (value == null)
                continue;
            foreach (var part in value.Split(','))
            {
                if (part.AsSpan().Trim().Equals(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }
}

/// <summary>
/// One RPC on one accepted WebSocket. The receive loop owns every read of the connection and
/// hands request messages to the service method; the method's responses are written from the
/// caller of <see cref="RunAsync"/>. The call ends by sending M if it has not been sent, then
/// S with the outcome, then a Close frame.
/// </summary>
internal sealed class ConnectWebSocketServerCall
{
    /// <summary>A client that upgrades must send M this soon, deadline or not.</summary>
    private static readonly TimeSpan FirstMessageTimeout = TimeSpan.FromSeconds(10);
    /// <summary>Bounds writing the outcome and waiting for the client's Close frame.</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    /// <summary>A response already being written when the RPC ends gets this long to finish.</summary>
    private static readonly TimeSpan SendGrace = TimeSpan.FromSeconds(1);

    private enum RequestState
    {
        AwaitingMetadata,
        Open,
        Ended,
    }

    private readonly HttpContext _httpContext;
    private readonly WebSocket _socket;
    private readonly ICodec _codec;
    private readonly bool _textCodec;
    private readonly ConnectMethodDescriptor _method;
    private readonly ConnectServerOptions _options;

    private readonly Channel<IMessage> _requests = Channel.CreateBounded<IMessage>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
    private readonly TaskCompletionSource<List<KeyValuePair<string, string>>> _metadata =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _rpc = new();
    private readonly CancellationTokenSource _sending = new();

    private readonly object _lock = new();
    private ConnectException? _failure;
    private WebSocketCloseStatus _failureClose;
    private bool _connectionEnded;
    private volatile bool _finishing;

    private TimeSpan? _timeout;
    private ConnectContext? _context;
    private bool _sentMetadata;

    internal ConnectWebSocketServerCall(
        HttpContext httpContext, WebSocket socket, ICodec codec, ConnectMethodDescriptor method, ConnectServerOptions options)
    {
        _httpContext = httpContext;
        _socket = socket;
        _codec = codec;
        _textCodec = ConnectWebSocket.IsTextCodec(codec);
        _method = method;
        _options = options;
    }

    internal async Task RunAsync(Func<object> service, long? timeoutMs, ConnectException? timeoutError, CancellationToken stopping)
    {
        _timeout = ConnectServerProtocol.ToTimeout(timeoutMs);
        // The deadline covers the whole RPC and starts when the handshake is accepted.
        var deadline = _httpContext.RequestAborted;
        var timeout = ConnectServerProtocol.StartTimeout(timeoutMs, _options, ref deadline);
        var deadlineRegistration = deadline.Register(static state => ((CancellationTokenSource)state!).Cancel(), _rpc);
        var stoppingRegistration = stopping.Register(static state => ((CancellationTokenSource)state!).Cancel(), _rpc);
        var graceRegistration = _rpc.Token.Register(() => _sending.CancelAfter(SendGrace));
        try
        {
            var receiving = ReceiveLoopAsync();

            ConnectException? outcome = null;
            var canceled = false;
            try
            {
                outcome = await DispatchAsync(service, timeoutError);
            }
            catch (ConnectException ex)
            {
                outcome = ex;
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            catch (Exception ex)
            {
                outcome = FindConnectException(ex) ?? new ConnectException(ConnectCode.Internal, "internal error");
            }

            // A failure of the stream itself outranks what the service method made of it.
            var close = WebSocketCloseStatus.NormalClosure;
            ConnectException? failure;
            lock (_lock)
            {
                failure = _failure;
                if (failure != null)
                    close = _failureClose;
            }
            if (failure != null)
            {
                outcome = failure;
            }
            else if (canceled)
            {
                if (timeout?.IsCancellationRequested == true)
                {
                    outcome = new ConnectException(ConnectCode.DeadlineExceeded, "deadline exceeded");
                }
                else if (stopping.IsCancellationRequested)
                {
                    outcome = new ConnectException(ConnectCode.Unavailable, "server is shutting down");
                    close = WebSocketCloseStatus.EndpointUnavailable;
                }
                else
                {
                    outcome = new ConnectException(ConnectCode.Canceled, "canceled");
                }
            }

            await FinishAsync(outcome, close, receiving);

            // The loop ends with the connection, which FinishAsync has closed or aborted.
            await receiving;
        }
        finally
        {
            // The registrations go first: none of them may cancel a disposed source.
            deadlineRegistration.Dispose();
            stoppingRegistration.Dispose();
            graceRegistration.Dispose();
            timeout?.Dispose();
            _rpc.Dispose();
            _sending.Dispose();
        }
    }

    /// <summary>Runs the RPC up to its last response message. Returns null when it succeeded.</summary>
    private async Task<ConnectException?> DispatchAsync(Func<object> service, ConnectException? timeoutError)
    {
        // Rejections of the RPC itself are reported in-band, without waiting for the client's M:
        // a browser can read S, but not the status of a refused handshake.
        if (_method.MethodType != ConnectMethodType.ClientStreaming && _method.MethodType != ConnectMethodType.BidiStreaming)
        {
            return new ConnectException(ConnectCode.Unimplemented,
                "WebSocket carries only client streaming and bidi streaming RPCs");
        }
        if (timeoutError != null)
            return timeoutError;

        var token = _rpc.Token;
        List<KeyValuePair<string, string>> metadata;
        try
        {
            metadata = await _metadata.Task.WaitAsync(FirstMessageTimeout, token);
        }
        catch (TimeoutException)
        {
            return new ConnectException(ConnectCode.DeadlineExceeded,
                $"no M message within {FirstMessageTimeout.TotalSeconds:0} seconds");
        }

        IDictionary<string, string> headers;
        try
        {
            headers = BuildRequestHeaders(metadata);
        }
        catch (ConnectWebSocketProtocolException ex)
        {
            Fail(ex, WebSocketCloseStatus.ProtocolError);
            return ex;
        }

        var context = new ConnectContext(headers, token) { Timeout = _timeout };
        _context = context;
        var requests = ReadRequestsAsync(token);

        if (_method.MethodType == ConnectMethodType.ClientStreaming)
        {
            var handler = _method.ClientStreamHandler;
            if (handler == null)
                return new ConnectException(ConnectCode.Unimplemented, "not implemented");

            var result = await StreamingInterceptors.ClientStream(_options, _method.Procedure, handler, service(), requests, context);
            await SendMetadataAsync(_sending.Token);
            await SendBodyAsync(result);
        }
        else
        {
            var handler = _method.BidiStreamHandler;
            if (handler == null)
                return new ConnectException(ConnectCode.Unimplemented, "not implemented");

            await foreach (var message in StreamingInterceptors.Bidi(_options, _method.Procedure, handler, service(), requests, context).WithCancellation(token))
            {
                await SendMetadataAsync(_sending.Token);
                await SendBodyAsync(message);
            }
        }
        return null;
    }

    /// <summary>
    /// The request messages as the service method reads them. As on an HTTP stream, waiting
    /// longer than <see cref="ConnectServerOptions.StreamIdleTimeoutMs"/> for the next one
    /// fails the RPC, so a client that stops sending without ending its stream does not hold
    /// the call open.
    /// </summary>
    private async IAsyncEnumerable<IMessage> ReadRequestsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var idleTimeoutMs = _options.StreamIdleTimeoutMs;
        while (true)
        {
            using var idle = idleTimeoutMs > 0 ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            idle?.CancelAfter(TimeSpan.FromMilliseconds(idleTimeoutMs));
            bool more;
            try
            {
                more = await _requests.Reader.WaitToReadAsync(idle?.Token ?? ct);
            }
            catch (OperationCanceledException) when (idle != null && idle.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new ConnectException(ConnectCode.DeadlineExceeded, $"stream idle timeout exceeded ({idleTimeoutMs} ms)");
            }
            if (!more)
                yield break;
            while (_requests.Reader.TryRead(out var message))
                yield return message;
        }
    }

    /// <summary>
    /// The request headers the service method sees: the handshake's, minus the ones that belong
    /// to the upgrade or to the protocol, then the client's M on top. Only M is held to the
    /// allow list, and a key outside it fails the RPC instead of being dropped.
    /// </summary>
    private IDictionary<string, string> BuildRequestHeaders(List<KeyValuePair<string, string>> metadata)
    {
        var allowed = _options.WebSocket.AllowedHeaders;
        List<string>? refused = null;
        foreach (var entry in metadata)
        {
            if (!allowed.Contains(entry.Key))
                (refused ??= new List<string>()).Add("\"" + entry.Key + "\"");
        }
        if (refused != null)
        {
            throw new ConnectWebSocketProtocolException(refused.Count == 1
                ? $"M message key {refused[0]} is not on the server's allow list"
                : $"M message keys {string.Join(", ", refused)} are not on the server's allow list");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in _httpContext.Request.Headers)
        {
            var name = header.Key;
            if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Connect-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            headers[name] = header.Value.ToString();
        }
        foreach (var entry in metadata)
        {
            headers[entry.Key] = entry.Value;
        }
        return headers;
    }

    /// <summary>
    /// Sends M with the response headers, once, before the first B or S. Headers set afterwards
    /// are not sent. A <c>connect-</c> header is left out of M and then fails the RPC.
    /// </summary>
    private async Task SendMetadataAsync(CancellationToken ct)
    {
        if (_sentMetadata)
            return;

        var metadata = ResponseMetadata(_context?.ResponseHeadersOrEmpty, out var reserved);
        using var buffer = new ArrayPoolBufferWriter();
        ConnectWebSocket.WriteMetadata(buffer, metadata);
        await SendAsync(WebSocketMessageType.Text, buffer.WrittenMemory, ct);
        _sentMetadata = true;

        if (reserved != null)
            throw new ConnectException(ConnectCode.Internal, $"response header \"{reserved}\" is reserved for the protocol");
    }

    private async Task SendBodyAsync(IMessage message)
    {
        using var buffer = new ArrayPoolBufferWriter(message.CalculateSize() + 16);
        buffer.GetSpan(1)[0] = ConnectWebSocket.MarkerBody;
        buffer.Advance(1);
        _codec.Serialize(message, buffer);
        await SendAsync(_textCodec ? WebSocketMessageType.Text : WebSocketMessageType.Binary, buffer.WrittenMemory, _sending.Token);
    }

    private async Task SendAsync(WebSocketMessageType type, ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        try
        {
            await _socket.SendAsync(message, type, endOfMessage: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ConnectionEnded();
            throw new ConnectException(ConnectCode.Canceled, "client closed the connection", ex);
        }
    }

    /// <summary>
    /// Turns response headers or trailers into metadata the protocol can carry: lower-case keys
    /// and trimmed values, without the entries that are not valid. A <c>connect-</c> key is
    /// reported through <paramref name="reserved"/> instead of sent.
    /// </summary>
    private static List<KeyValuePair<string, string>> ResponseMetadata(Dictionary<string, string>? source, out string? reserved)
    {
        reserved = null;
        var metadata = new List<KeyValuePair<string, string>>(source?.Count ?? 0);
        if (source == null)
            return metadata;

        foreach (var entry in source)
        {
            var key = entry.Key.ToLowerInvariant();
            if (key.StartsWith("connect-", StringComparison.Ordinal))
            {
                reserved ??= key;
                continue;
            }
            if (!ConnectWebSocket.IsMetadataKey(key))
                continue;
            var value = ConnectWebSocket.TrimValue(entry.Value);
            if (!ConnectWebSocket.IsMetadataValue(value))
                continue;
            metadata.Add(new KeyValuePair<string, string>(key, value));
        }
        return metadata;
    }

    private async Task FinishAsync(ConnectException? outcome, WebSocketCloseStatus close, Task receiving)
    {
        // From here on the receive loop discards what the client sends.
        _finishing = true;
        _rpc.Cancel();

        using var closing = new CancellationTokenSource(CloseTimeout);
        try
        {
            bool ended;
            lock (_lock)
            {
                ended = _connectionEnded;
            }
            if (ended)
            {
                // The client is gone or has canceled: there is no S to send, only its Close
                // frame to answer.
                if (_socket.State == WebSocketState.CloseReceived)
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, closing.Token);
                return;
            }

            try
            {
                await SendMetadataAsync(closing.Token);
            }
            catch (ConnectException ex) when (ex.Code == ConnectCode.Internal)
            {
                outcome ??= ex;
            }

            var trailers = ResponseMetadata(_context?.ResponseTrailersOrEmpty, out var reserved);
            if (reserved != null)
            {
                outcome ??= new ConnectException(ConnectCode.Internal,
                    $"response trailer \"{reserved}\" is reserved for the protocol");
            }

            var endStream = Encoding.UTF8.GetBytes("S" + ConnectServerStreamHandler.BuildEndStreamJson(outcome, trailers));
            await SendAsync(WebSocketMessageType.Text, endStream, closing.Token);
            await _socket.CloseOutputAsync(close, null, closing.Token);

            // Reading on until the client's Close frame keeps a reset of the connection from
            // destroying S before the client has read it.
            await receiving.WaitAsync(closing.Token);
        }
        catch (Exception)
        {
            // Nothing more can be told to a client that cannot be written to.
        }
        finally
        {
            if (_socket.State == WebSocketState.Aborted)
            {
                // The WebSocket gave up on what it read, after sending its own Close frame where
                // it could. Returning now would close the connection under whatever the client
                // is still sending, and the reset could destroy that frame before the client
                // reads it. Wait for the client to close the connection instead.
                try
                {
                    await Task.Delay(CloseTimeout, _httpContext.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                }
            }
            else if (_socket.State != WebSocketState.Closed)
            {
                _socket.Abort();
            }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        using var buffer = new ArrayPoolBufferWriter(4096);
        var state = RequestState.AwaitingMetadata;
        var discarding = false;
        try
        {
            while (true)
            {
                buffer.Clear();
                var limit = state == RequestState.AwaitingMetadata
                    ? ConnectWebSocket.MaxMetadataBytes
                    : _options.EffectiveReceiveLimit;

                ValueWebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer.GetMemory(4096), CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        // Before S this is the client canceling; after S it completes the close.
                        if (!_finishing)
                            ConnectionEnded();
                        return;
                    }

                    discarding |= _finishing;
                    if (discarding)
                        continue;

                    buffer.Advance(result.Count);
                    // The marker byte does not count towards the limit.
                    if (buffer.WrittenCount - 1 > limit)
                    {
                        Fail(new ConnectException(ConnectCode.ResourceExhausted, $"message size exceeds limit {limit}"),
                            WebSocketCloseStatus.MessageTooBig);
                        discarding = true;
                    }
                }
                while (!result.EndOfMessage);

                if (discarding)
                    continue;

                try
                {
                    var message = Accept(buffer.WrittenMemory, result.MessageType == WebSocketMessageType.Text, ref state);
                    if (message != null)
                        await _requests.Writer.WriteAsync(message, _rpc.Token);
                }
                catch (ConnectWebSocketProtocolException ex)
                {
                    Fail(ex, WebSocketCloseStatus.ProtocolError);
                    discarding = true;
                }
                catch (OperationCanceledException)
                {
                    // The RPC is over. Keep reading, so that the client's writes do not block.
                    discarding = true;
                }
            }
        }
        catch (Exception)
        {
            // The connection ended without a Close frame, or the WebSocket refused what it read:
            // text that is not UTF-8 closes with 1007 and no S.
            ConnectionEnded();
        }
        finally
        {
            _metadata.TrySetCanceled();
            _requests.Writer.TryComplete(new ConnectException(ConnectCode.Canceled, "client closed the connection"));
        }
    }

    /// <summary>
    /// Applies one client message to the request state. Returns the request message of a B,
    /// or null for M and C.
    /// </summary>
    private IMessage? Accept(ReadOnlyMemory<byte> message, bool textFrame, ref RequestState state)
    {
        var marker = ConnectWebSocket.ReadMarker(message.Span, textFrame, _textCodec);
        var payload = message.Slice(1);

        switch (state)
        {
            case RequestState.AwaitingMetadata:
                if (marker != ConnectWebSocket.MarkerMetadata)
                    throw new ConnectWebSocketProtocolException($"first message is {(char)marker}, expected M");
                _metadata.TrySetResult(ConnectWebSocket.ReadMetadata(payload.Span, fromClient: true));
                state = RequestState.Open;
                return null;

            case RequestState.Open when marker == ConnectWebSocket.MarkerBody:
                try
                {
                    return _codec.Deserialize(payload, _method.RequestParser);
                }
                catch (Exception ex) when (ex is InvalidProtocolBufferException || ex is InvalidJsonException || ex is FormatException)
                {
                    throw new ConnectWebSocketProtocolException("unmarshal message: " + ex.Message, ConnectCode.InvalidArgument);
                }

            case RequestState.Open when marker == ConnectWebSocket.MarkerClientEnd:
                _requests.Writer.TryComplete();
                state = RequestState.Ended;
                return null;

            case RequestState.Open:
                throw new ConnectWebSocketProtocolException($"unexpected {(char)marker} message from a client");

            default:
                throw new ConnectWebSocketProtocolException($"{(char)marker} message after C");
        }
    }

    /// <summary>Records the first failure of the stream; FinishAsync reports it in S.</summary>
    private void Fail(ConnectException error, WebSocketCloseStatus close)
    {
        lock (_lock)
        {
            if (_failure == null)
            {
                _failure = error;
                _failureClose = close;
            }
        }
        _metadata.TrySetException(error);
        _requests.Writer.TryComplete(error);
        _rpc.Cancel();
    }

    /// <summary>The connection ended before S was sent, which cancels the RPC.</summary>
    private void ConnectionEnded()
    {
        lock (_lock)
        {
            _connectionEnded = true;
        }
        _rpc.Cancel();
    }

    private static ConnectException? FindConnectException(Exception ex)
    {
        for (Exception? inner = ex; inner != null; inner = inner.InnerException)
        {
            if (inner is ConnectException connectException)
                return connectException;
        }
        return null;
    }
}
