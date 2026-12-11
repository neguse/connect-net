using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ConnectNet.Pooling;
using Google.Protobuf;

namespace ConnectNet.Client;

/// <summary>
/// One RPC on one WebSocket. A single task connects, sends the request headers in M, and then
/// owns every read of the connection: it hands response messages to the caller through a
/// queue and reads on after the RPC has ended, until the server closes.
/// </summary>
/// <remarks>
/// The RPC ends once, with the first of: the server's S, a protocol error, the loss of the
/// connection, the deadline, or cancellation. Whatever ends it also closes the WebSocket.
/// </remarks>
internal sealed class WebSocketCall<TReq, TRes> : IDisposable
    where TReq : IMessage<TReq>
    where TRes : IMessage<TRes>, new()
{
    /// <summary>Bounds sending the Close frame and waiting for the server's.</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    /// <summary>A message being sent when the RPC ends gets this long before the connection is dropped.</summary>
    private static readonly TimeSpan SendGrace = TimeSpan.FromSeconds(1);
    /// <summary>The largest timeout the protocol can express: ten digits of milliseconds.</summary>
    private const long MaxTimeoutMs = 9_999_999_999;

    private static readonly byte[] ClientEnd = { ConnectWebSocket.MarkerClientEnd };

    private readonly Uri _baseUri;
    private readonly string _procedure;
    private readonly string _subprotocol;
    private readonly ICodec _codec;
    private readonly bool _textCodec;
    private readonly ConnectChannelOptions _channelOptions;
    private readonly CallOptions? _options;
    private readonly bool _singleResponse;
    private readonly ClientCallScope _scope;
    private readonly CancellationTokenRegistration _cancelRegistration;

    private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
    private readonly ResponseQueue<TRes> _responses = new ResponseQueue<TRes>();
    private readonly TaskCompletionSource<bool> _started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _responseStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _ended = new CancellationTokenSource();

    private readonly object _lock = new object();
    private Task? _run;
    private Task? _closeSend;
    private ClientWebSocket? _socket;
    private volatile bool _hasEnded;
    private ConnectException? _error;

    /// <param name="singleResponse">
    /// The RPC is client streaming: its response is exactly one message.
    /// </param>
    internal WebSocketCall(
        Uri baseUri,
        string procedure,
        ICodec codec,
        ConnectChannelOptions channelOptions,
        CallOptions? options,
        bool singleResponse,
        CancellationToken ct)
    {
        _baseUri = baseUri;
        _procedure = procedure;
        _subprotocol = ConnectWebSocket.SubprotocolPrefix + codec.Name;
        _codec = codec;
        _textCodec = ConnectWebSocket.IsTextCodec(codec);
        _channelOptions = channelOptions;
        _options = options;
        _singleResponse = singleResponse;
        _scope = new ClientCallScope(options?.Timeout, ct);
        // Registered last: a token that is already canceled ends the call right here.
        _cancelRegistration = _scope.Token.Register(
            () => End(_scope.Normalize(new OperationCanceledException()) as ConnectException, WebSocketCloseStatus.NormalClosure));
    }

    /// <summary>
    /// The procedure's URL as a WebSocket URL. The timeout travels in the query string,
    /// because a browser cannot set a header on the handshake.
    /// </summary>
    /// <param name="timeoutMs">The time the call has left when it connects, or null for a call without a timeout.</param>
    internal static Uri BuildUri(Uri baseUri, string procedure, long? timeoutMs)
    {
        var http = ConnectChannel.BuildProcedureUri(baseUri, procedure);
        var builder = new UriBuilder(http)
        {
            Scheme = string.Equals(http.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Port = http.IsDefaultPort ? -1 : http.Port,
        };
        if (timeoutMs is long value && value <= MaxTimeoutMs)
        {
            builder.Query = ConnectWebSocket.TimeoutQueryParameter + "=" + value.ToString(CultureInfo.InvariantCulture);
        }
        return builder.Uri;
    }

    /// <summary>
    /// Connects on the first use of the call. The task completes when the request headers
    /// have been sent or the call has ended; it never fails, the call's outcome does.
    /// </summary>
    private Task StartAsync()
    {
        lock (_lock)
        {
            _run ??= Task.Run(RunAsync);
        }
        return _started.Task;
    }

    private async Task RunAsync()
    {
        ClientWebSocket socket;
        lock (_lock)
        {
            if (_hasEnded)
                return;
            _socket = socket = new ClientWebSocket();
        }

        try
        {
            var metadata = RequestMetadata(_options?.Headers);
            socket.Options.AddSubProtocol(_subprotocol);
            _channelOptions.WebSocket.Configure?.Invoke(socket.Options);
            var uri = BuildUri(_baseUri, _procedure, _scope.MillisecondsLeft());
            await WebSocketHandshake.ConnectAsync(socket, uri, _channelOptions.MaxResponseBytes, _scope.Token).ConfigureAwait(false);
            if (!string.Equals(socket.SubProtocol, _subprotocol, StringComparison.Ordinal))
            {
                throw new ConnectException(ConnectCode.Internal,
                    $"server selected subprotocol \"{socket.SubProtocol}\", expected \"{_subprotocol}\"");
            }

            using (var buffer = new ArrayPoolBufferWriter())
            {
                ConnectWebSocket.WriteMetadata(buffer, metadata);
                await SendAsync(WebSocketMessageType.Text, buffer.WrittenMemory).ConfigureAwait(false);
            }
            _started.TrySetResult(true);

            await ReceiveLoopAsync(socket).ConfigureAwait(false);
        }
        catch (ConnectException ex)
        {
            End(ex, null);
        }
        catch (OperationCanceledException ex)
        {
            End(_scope.Normalize(ex) as ConnectException, null);
        }
        catch (Exception ex)
        {
            End(new ConnectException(ConnectCode.Unavailable, "WebSocket handshake failed: " + ex.Message, ex), null);
        }
    }

    /// <summary>
    /// The request headers as M metadata. A header the protocol cannot carry fails the call
    /// here, before it reaches a server that would refuse the whole RPC for it.
    /// </summary>
    internal static List<KeyValuePair<string, string>> RequestMetadata(IDictionary<string, string>? headers)
    {
        var metadata = new List<KeyValuePair<string, string>>(headers?.Count ?? 0);
        if (headers == null)
            return metadata;

        foreach (var header in headers)
        {
            var key = header.Key.ToLowerInvariant();
            var value = ConnectWebSocket.TrimValue(header.Value ?? "");
            var valid = ConnectWebSocket.IsMetadataKey(key)
                && !ConnectWebSocket.IsReservedRequestKey(key)
                && ConnectWebSocket.IsMetadataValue(value);
            if (!valid)
            {
                throw new ConnectException(ConnectCode.InvalidArgument,
                    $"request header \"{header.Key}\" cannot be sent over WebSocket");
            }

            // Keys that differ only in case are one key, and a key may appear once.
            var existing = metadata.FindIndex(entry => entry.Key == key);
            if (existing >= 0)
                metadata[existing] = new KeyValuePair<string, string>(key, metadata[existing].Value + "," + value);
            else
                metadata.Add(new KeyValuePair<string, string>(key, value));
        }
        return metadata;
    }

    internal async Task SendAsync(TReq message)
    {
        await StartAsync().ConfigureAwait(false);

        using var buffer = new ArrayPoolBufferWriter(message.CalculateSize() + 16);
        buffer.GetSpan(1)[0] = ConnectWebSocket.MarkerBody;
        buffer.Advance(1);
        _codec.Serialize(message, buffer);
        await SendAsync(_textCodec ? WebSocketMessageType.Text : WebSocketMessageType.Binary, buffer.WrittenMemory).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends C, once. The task fails when C could not be sent, which the call's outcome
    /// explains.
    /// </summary>
    internal Task CloseSendAsync()
    {
        lock (_lock)
        {
            return _closeSend ??= SendClientEndAsync();
        }
    }

    private async Task SendClientEndAsync()
    {
        await StartAsync().ConfigureAwait(false);
        await SendAsync(WebSocketMessageType.Text, ClientEnd).ConfigureAwait(false);
    }

    private async Task SendAsync(WebSocketMessageType type, ReadOnlyMemory<byte> message)
    {
        try
        {
            await _sendLock.WaitAsync(_ended.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw EndedError();
        }

        try
        {
            // Once the call has ended, only a Close frame may follow.
            if (_hasEnded)
                throw EndedError();
            await _socket!.SendAsync(message, type, true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is ConnectException))
        {
            throw _hasEnded
                ? EndedError()
                : new ConnectException(ConnectCode.Unavailable, "connection closed before end of stream", ex);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>What a send reports after the call has ended.</summary>
    private ConnectException EndedError()
        => _error ?? new ConnectException(ConnectCode.Unavailable, "the server ended the stream");

    /// <summary>
    /// Reads the next response message. <c>hasMessage</c> is false when the stream ended
    /// without an error. Canceling <paramref name="ct"/> cancels the RPC.
    /// </summary>
    internal async Task<(bool hasMessage, TRes message)> ReadAsync(CancellationToken ct)
    {
        // The token ends the wait for the handshake as it ends the wait for a message.
        using (ct.Register(() => End(new ConnectException(ConnectCode.Canceled, "the call was canceled"), WebSocketCloseStatus.NormalClosure)))
        {
            await StartAsync().ConfigureAwait(false);
        }
        try
        {
            return await _responses.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var canceled = new ConnectException(ConnectCode.Canceled, "the call was canceled");
            End(canceled, WebSocketCloseStatus.NormalClosure);
            throw _error ?? canceled;
        }
    }

    /// <summary>Completes when the server's M has arrived.</summary>
    internal async Task WaitForResponseAsync()
    {
        await StartAsync().ConfigureAwait(false);
        await _responseStarted.Task.ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket)
    {
        using var buffer = new ArrayPoolBufferWriter(4096);
        var receivedMetadata = false;
        var bodies = 0;
        try
        {
            while (true)
            {
                buffer.Clear();
                var limit = receivedMetadata ? _channelOptions.MaxResponseBytes : ConnectWebSocket.MaxMetadataBytes;
                // What arrives after the call has ended is read and dropped.
                var discarding = _hasEnded;

                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.GetMemory(4096), CancellationToken.None).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        End(ClosedWithoutEndStream(socket.CloseStatus), WebSocketCloseStatus.NormalClosure);
                        return;
                    }
                    if (discarding)
                        continue;

                    buffer.Advance(result.Count);
                    // The marker byte does not count towards the limit.
                    if (buffer.WrittenCount - 1 > limit)
                    {
                        End(new ConnectException(ConnectCode.ResourceExhausted, $"message size exceeds limit {limit}"),
                            WebSocketCloseStatus.MessageTooBig);
                        discarding = true;
                    }
                }
                while (!result.EndOfMessage);

                if (discarding || _hasEnded)
                    continue;

                try
                {
                    var marker = ConnectWebSocket.ReadMarker(buffer.WrittenSpan, result.MessageType == WebSocketMessageType.Text, _textCodec);
                    var payload = buffer.WrittenMemory.Slice(1);
                    if (!receivedMetadata && marker != ConnectWebSocket.MarkerMetadata)
                        throw new ConnectWebSocketProtocolException($"first message is {(char)marker}, expected M");

                    switch (marker)
                    {
                        case ConnectWebSocket.MarkerMetadata:
                            if (receivedMetadata)
                                throw new ConnectWebSocketProtocolException("second M message");
                            receivedMetadata = true;
                            var metadata = ConnectWebSocket.ReadMetadata(payload.Span, fromClient: false);
                            if (_options != null)
                            {
                                foreach (var entry in metadata)
                                {
                                    _options.ResponseHeaders[entry.Key] = entry.Value;
                                }
                            }
                            _responseStarted.TrySetResult(true);
                            break;

                        case ConnectWebSocket.MarkerBody:
                            if (_singleResponse && bodies == 1)
                            {
                                End(new ConnectException(ConnectCode.Unimplemented, "unexpected extra response in client stream"),
                                    (WebSocketCloseStatus)ConnectWebSocket.ClientErrorCloseStatus);
                                break;
                            }
                            bodies++;
                            await _responses.WriteAsync(Deserialize(payload), _ended.Token).ConfigureAwait(false);
                            break;

                        case ConnectWebSocket.MarkerServerEnd:
                            var error = ReadEndStream(payload);
                            if (error == null && _singleResponse && bodies == 0)
                                error = new ConnectException(ConnectCode.Unimplemented, "no response message received");
                            End(error, WebSocketCloseStatus.NormalClosure);
                            break;

                        default:
                            throw new ConnectWebSocketProtocolException($"unexpected {(char)marker} message from a server");
                    }
                }
                catch (ConnectWebSocketProtocolException ex)
                {
                    End(ex, (WebSocketCloseStatus)ConnectWebSocket.ClientErrorCloseStatus);
                }
                catch (OperationCanceledException)
                {
                    // The call ended while the caller had not read the previous message.
                }
            }
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.Faulted)
        {
            // The WebSocket refused what it read, such as text that is not UTF-8, and has
            // already closed the connection.
            End(new ConnectException(ConnectCode.Internal, "server sent an invalid WebSocket message: " + ex.Message, ex), null);
        }
        catch (Exception ex)
        {
            End(new ConnectException(ConnectCode.Unavailable, "connection closed before end of stream: " + ex.Message, ex), null);
        }
    }

    private TRes Deserialize(ReadOnlyMemory<byte> payload)
    {
        try
        {
            return _codec.Deserialize<TRes>(payload);
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException || ex is InvalidJsonException || ex is FormatException || ex is JsonException)
        {
            throw new ConnectWebSocketProtocolException("unmarshal message: " + ex.Message, ConnectCode.InvalidArgument);
        }
    }

    /// <summary>
    /// Reads the payload of S: applies its trailers and returns the error it carries, or null
    /// when the RPC succeeded.
    /// </summary>
    private ConnectException? ReadEndStream(ReadOnlyMemory<byte> payload)
    {
        using var document = ConnectException.TryParseJson(payload);
        if (document == null)
            throw new ConnectWebSocketProtocolException("S message is not JSON");
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ConnectWebSocketProtocolException("S message is not a JSON object");
        return ConnectChannel.ReadEndStream(document.RootElement, _options);
    }

    /// <summary>The error of a stream whose connection closed before S.</summary>
    private static ConnectException ClosedWithoutEndStream(WebSocketCloseStatus? status)
    {
        switch (status)
        {
            case WebSocketCloseStatus.InvalidPayloadData:
                return new ConnectException(ConnectCode.Internal, "server rejected a message (close code 1007)");
            case WebSocketCloseStatus.MessageTooBig:
                return new ConnectException(ConnectCode.ResourceExhausted, "message too big for the server (close code 1009)");
            default:
                return new ConnectException(ConnectCode.Unavailable,
                    $"connection closed before end of stream (close code {(status is WebSocketCloseStatus code ? ((int)code).ToString(CultureInfo.InvariantCulture) : "none")})");
        }
    }

    /// <summary>
    /// Ends the RPC with its outcome, null for success. Only the first call has an effect.
    /// With a close code, the WebSocket is closed with it; without one the connection is
    /// already unusable and is dropped.
    /// </summary>
    private void End(ConnectException? error, WebSocketCloseStatus? close)
    {
        ClientWebSocket? socket;
        Task? run;
        lock (_lock)
        {
            if (_hasEnded)
                return;
            _hasEnded = true;
            _error = error;
            socket = _socket;
            run = _run;
        }

        _responses.Complete(error);
        _started.TrySetResult(true);
        if (error == null)
        {
            _responseStarted.TrySetResult(true);
        }
        else if (_responseStarted.TrySetException(error))
        {
            // Nobody may be waiting for the response to start.
            _ = _responseStarted.Task.Exception;
        }
        _ended.Cancel();

        if (socket != null)
            _ = CloseAsync(socket, run, close);
    }

    private async Task CloseAsync(ClientWebSocket socket, Task? run, WebSocketCloseStatus? close)
    {
        try
        {
            if (close is WebSocketCloseStatus status && await _sendLock.WaitAsync(SendGrace).ConfigureAwait(false))
            {
                // The lock is kept: nothing may follow a Close frame.
                using var timeout = new CancellationTokenSource(CloseTimeout);
                await socket.CloseOutputAsync(status, null, timeout.Token).ConfigureAwait(false);

                // The receiving task reads on until the server's Close frame. Dropping the
                // connection before that could reset it and destroy the frame just sent.
                if (run != null)
                    await Task.WhenAny(run, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The connection is dropped below either way.
        }
        finally
        {
            socket.Dispose();
        }
    }

    public void Dispose()
    {
        End(new ConnectException(ConnectCode.Canceled, "the call was disposed"), WebSocketCloseStatus.NormalClosure);
        _cancelRegistration.Dispose();
        _scope.Dispose();
    }
}
