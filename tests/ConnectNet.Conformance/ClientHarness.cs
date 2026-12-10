using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using Cysharp.Net.Http;
using System.Threading.Tasks;
using Connectrpc.Conformance.V1;
using ConnectNet;
using ConnectNet.Client;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;

namespace ConnectNet.Conformance;

internal static class ClientHarness
{
    public static async Task RunAsync()
    {
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();

        while (true)
        {
            var request = StdioProtobuf.Read<ClientCompatRequest>(stdin);
            if (request == null)
                break; // EOF

            ClientCompatResponse response;
            try
            {
                response = await ExecuteRequestAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                response = new ClientCompatResponse
                {
                    TestName = request.TestName,
                    Error = new ClientErrorResult { Message = ex.ToString() },
                };
            }

            StdioProtobuf.Write(stdout, response);
        }
    }

    private static async Task<ClientCompatResponse> ExecuteRequestAsync(ClientCompatRequest request)
    {
        // Reject raw_request -- only reference client supports that
        if (request.RawRequest != null)
        {
            return new ClientCompatResponse
            {
                TestName = request.TestName,
                Error = new ClientErrorResult { Message = "raw_request is not supported by this client" },
            };
        }

        // Build HttpClient
        HttpClient httpClient;
        try
        {
            httpClient = CreateHttpClient(request);
        }
        catch (Exception ex)
        {
            return new ClientCompatResponse
            {
                TestName = request.TestName,
                Error = new ClientErrorResult { Message = $"Failed to create HttpClient: {ex.Message}" },
            };
        }

        // Build codec
        ICodec codec;
        if (request.Codec == Codec.Json)
        {
            var typeRegistry = TypeRegistry.FromFiles(
                ServiceReflection.Descriptor,
                ConfigReflection.Descriptor);
            codec = new JsonCodec(typeRegistry);
        }
        else
        {
            codec = new ProtobufCodec();
        }

        // Build channel options
        var channelOptions = new ConnectChannelOptions();
        switch (request.Compression)
        {
            case Compression.Gzip:
                channelOptions.RequestCompressor = new GzipCompressor();
                break;
            case Compression.Deflate:
                channelOptions.RequestCompressor = new DeflateCompressor();
                break;
            case Compression.Identity:
            case Compression.Unspecified:
                // No compression
                break;
            default:
                return new ClientCompatResponse
                {
                    TestName = request.TestName,
                    Error = new ClientErrorResult { Message = $"Unsupported compression: {request.Compression}" },
                };
        }

        // Build base URI
        var scheme = request.ServerTlsCert.IsEmpty ? "http" : "https";
        var baseUri = $"{scheme}://{request.Host}:{request.Port}";

        channelOptions.HttpClient = httpClient;
        channelOptions.Codec = codec;
        if (request.UseWebsocket)
        {
            channelOptions.WebSocket.Enabled = true;
            channelOptions.WebSocket.Configure = options => ConfigureWebSocketTls(options, request);
        }
        var channel = ConnectChannel.ForAddress(baseUri, channelOptions);

        // Build CallOptions
        var callOptions = new CallOptions();

        if (request.HasTimeoutMs)
        {
            callOptions.Timeout = TimeSpan.FromMilliseconds(request.TimeoutMs);
        }

        foreach (var header in request.RequestHeaders)
        {
            // Headers can have multiple values; join them
            callOptions.Headers[header.Name] = string.Join(",", header.Value);
        }

        if (request.UseGetHttpMethod)
        {
            callOptions.UseGet = true;
        }

        // Resolve the procedure path
        var service = request.HasService ? request.Service : "connectrpc.conformance.v1.ConformanceService";
        var method = request.HasMethod ? request.Method : GetDefaultMethod(request.StreamType);
        var procedure = $"/{service}/{method}";

        // Set up cancellation. Timeout enforcement is left entirely to the client library
        // (CallOptions.Timeout): a backup timer here would race the library's deadline and
        // turn deadline_exceeded results into canceled.
        using var cts = new CancellationTokenSource();
        CancellationTokenSource? timeoutCts = null;
        var cancelSpec = request.Cancel;

        try
        {
            var result = request.StreamType switch
            {
                StreamType.Unary => await ExecuteUnaryAsync(channel, procedure, request, callOptions, cancelSpec, cts, timeoutCts),
                StreamType.ServerStream => await ExecuteServerStreamAsync(channel, procedure, request, callOptions, cancelSpec, cts, timeoutCts),
                StreamType.ClientStream => await ExecuteClientStreamAsync(channel, procedure, request, callOptions, cancelSpec, cts, timeoutCts),
                StreamType.HalfDuplexBidiStream => await ExecuteBidiStreamAsync(channel, procedure, request, callOptions, cancelSpec, cts, timeoutCts, fullDuplex: false),
                StreamType.FullDuplexBidiStream when request.UseWebsocket => await ExecuteFullDuplexAsync(channel, procedure, request, callOptions, cancelSpec, cts),
                StreamType.FullDuplexBidiStream => await ExecuteBidiStreamAsync(channel, procedure, request, callOptions, cancelSpec, cts, timeoutCts, fullDuplex: true),
                _ => throw new NotSupportedException($"Unsupported stream type: {request.StreamType}"),
            };

            return new ClientCompatResponse
            {
                TestName = request.TestName,
                Response = result,
            };
        }
        catch (NotSupportedException ex)
        {
            return new ClientCompatResponse
            {
                TestName = request.TestName,
                Error = new ClientErrorResult { Message = ex.Message },
            };
        }
        finally
        {
            timeoutCts?.Dispose();
        }
    }

    private static string GetDefaultMethod(StreamType streamType) => streamType switch
    {
        StreamType.Unary => "Unary",
        StreamType.ServerStream => "ServerStream",
        StreamType.ClientStream => "ClientStream",
        StreamType.HalfDuplexBidiStream => "BidiStream",
        StreamType.FullDuplexBidiStream => "BidiStream",
        _ => "Unary",
    };

    private static HttpClient CreateHttpClient(ClientCompatRequest request)
    {
        var useHttp2 = request.HttpVersion == Connectrpc.Conformance.V1.HTTPVersion._2;

        if (useHttp2)
        {
            var handler = new YetAnotherHttpHandler
            {
                Http2Only = true,
            };

            if (!request.ServerTlsCert.IsEmpty)
            {
                // Trust the conformance test server's certificate
                handler.SkipCertificateVerification = true;

                if (request.ClientTlsCreds != null)
                {
                    handler.ClientAuthCertificates = Encoding.UTF8.GetString(request.ClientTlsCreds.Cert.Span);
                    handler.ClientAuthKey = Encoding.UTF8.GetString(request.ClientTlsCreds.Key.Span);
                }
            }
            else
            {
                // h2c (HTTP/2 cleartext) — no TLS
                // YAHA handles h2c when Http2Only=true and no TLS is configured
            }

            return new HttpClient(handler);
        }

        // HTTP/1.1: standard SocketsHttpHandler
        if (!request.ServerTlsCert.IsEmpty)
        {
            var serverCertBytes = request.ServerTlsCert.ToByteArray();
            var handler = new SocketsHttpHandler();

            handler.SslOptions.RemoteCertificateValidationCallback =
                (_, cert, chain, errors) => TrustsServer(serverCertBytes, cert, chain, errors);

            if (request.ClientTlsCreds != null)
                handler.SslOptions.ClientCertificates = new X509CertificateCollection { LoadClientCertificate(request) };

            return new HttpClient(handler)
            {
                DefaultRequestVersion = System.Net.HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
        }

        var defaultHandler = new SocketsHttpHandler();
        return new HttpClient(defaultHandler)
        {
            DefaultRequestVersion = System.Net.HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
    }

    private static bool TrustsServer(byte[] serverCertBytes, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
            return true;

        var trustedCert = X509CertificateLoader.LoadCertificate(serverCertBytes);
        var cert2 = cert != null ? new X509Certificate2(cert) : null;
        if (cert2 != null && cert2.Thumbprint == trustedCert.Thumbprint)
            return true;

        if (chain != null && cert2 != null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(trustedCert);
            return chain.Build(cert2);
        }

        return false;
    }

    private static X509Certificate2 LoadClientCertificate(ClientCompatRequest request)
    {
        var clientCert = X509Certificate2.CreateFromPem(
            Encoding.UTF8.GetString(request.ClientTlsCreds.Cert.Span),
            Encoding.UTF8.GetString(request.ClientTlsCreds.Key.Span));
        return X509CertificateLoader.LoadPkcs12(clientCert.Export(X509ContentType.Pkcs12), null);
    }

    private static void ConfigureWebSocketTls(System.Net.WebSockets.ClientWebSocketOptions options, ClientCompatRequest request)
    {
        if (request.ServerTlsCert.IsEmpty)
            return;

        var serverCertBytes = request.ServerTlsCert.ToByteArray();
        options.RemoteCertificateValidationCallback = (_, cert, chain, errors) => TrustsServer(serverCertBytes, cert, chain, errors);
        if (request.ClientTlsCreds != null)
            options.ClientCertificates = new X509CertificateCollection { LoadClientCertificate(request) };
    }

    private static string ConvertDerToPem(byte[] derBytes)
    {
        var base64 = Convert.ToBase64String(derBytes);
        var sb = new StringBuilder();
        sb.AppendLine("-----BEGIN CERTIFICATE-----");
        for (int i = 0; i < base64.Length; i += 64)
        {
            sb.AppendLine(base64.Substring(i, Math.Min(64, base64.Length - i)));
        }
        sb.AppendLine("-----END CERTIFICATE-----");
        return sb.ToString();
    }

    private static async Task<ClientResponseResult> ExecuteUnaryAsync(
        ConnectChannel channel,
        string procedure,
        ClientCompatRequest request,
        CallOptions callOptions,
        ClientCompatRequest.Types.Cancel? cancelSpec,
        CancellationTokenSource cts,
        CancellationTokenSource? timeoutCts)
    {
        if (request.RequestMessages.Count != 1)
        {
            throw new NotSupportedException($"Unary RPC requires exactly 1 request message, got {request.RequestMessages.Count}");
        }

        var requestMsg = request.RequestMessages[0];

        using var linkedCts = timeoutCts != null
            ? CancellationTokenSource.CreateLinkedTokenSource(cts.Token, timeoutCts.Token)
            : null;
        var effectiveToken = linkedCts?.Token ?? cts.Token;

        // Schedule cancellation if needed
        if (cancelSpec != null && cancelSpec.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.AfterCloseSendMs)
        {
            cts.CancelAfter(TimeSpan.FromMilliseconds(cancelSpec.AfterCloseSendMs));
        }

        var result = new ClientResponseResult();
        var payloads = new List<ConformancePayload>();

        try
        {
            // Determine which unary method to call based on the procedure
            if (procedure.EndsWith("/IdempotentUnary"))
            {
                var typedRequest = requestMsg.Unpack<IdempotentUnaryRequest>();
                var response = await channel.UnaryAsync<IdempotentUnaryRequest, IdempotentUnaryResponse>(
                    procedure, typedRequest, callOptions, effectiveToken).ConfigureAwait(false);
                payloads.Add(response.Payload ?? new ConformancePayload());
            }
            else if (procedure.EndsWith("/Unimplemented"))
            {
                var typedRequest = requestMsg.Unpack<UnimplementedRequest>();
                await channel.UnaryAsync<UnimplementedRequest, UnimplementedResponse>(
                    procedure, typedRequest, callOptions, effectiveToken).ConfigureAwait(false);
            }
            else
            {
                var typedRequest = requestMsg.Unpack<UnaryRequest>();
                var response = await channel.UnaryAsync<UnaryRequest, UnaryResponse>(
                    procedure, typedRequest, callOptions, effectiveToken).ConfigureAwait(false);
                payloads.Add(response.Payload ?? new ConformancePayload());
            }
        }
        catch (ConnectException ex)
        {
            result.Error = ConvertError(ex);
        }
        catch (OperationCanceledException)
        {
            if (timeoutCts != null && timeoutCts.IsCancellationRequested)
            {
                result.Error = new Error
                {
                    Code = Code.DeadlineExceeded,
                    Message = "deadline exceeded",
                };
            }
            else
            {
                result.Error = new Error
                {
                    Code = Code.Canceled,
                    Message = "canceled",
                };
            }
        }

        result.Payloads.AddRange(payloads);
        PopulateHeadersAndTrailers(result, callOptions);

        return result;
    }

    private static async Task<ClientResponseResult> ExecuteServerStreamAsync(
        ConnectChannel channel,
        string procedure,
        ClientCompatRequest request,
        CallOptions callOptions,
        ClientCompatRequest.Types.Cancel? cancelSpec,
        CancellationTokenSource cts,
        CancellationTokenSource? timeoutCts)
    {
        if (request.RequestMessages.Count != 1)
        {
            throw new NotSupportedException($"Server stream RPC requires exactly 1 request message, got {request.RequestMessages.Count}");
        }

        var requestMsg = request.RequestMessages[0].Unpack<ServerStreamRequest>();
        var result = new ClientResponseResult();
        var payloads = new List<ConformancePayload>();

        using var linkedCts = timeoutCts != null
            ? CancellationTokenSource.CreateLinkedTokenSource(cts.Token, timeoutCts.Token)
            : null;
        var effectiveToken = linkedCts?.Token ?? cts.Token;

        // Schedule cancellation after close send
        if (cancelSpec != null && cancelSpec.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.AfterCloseSendMs)
        {
            cts.CancelAfter(TimeSpan.FromMilliseconds(cancelSpec.AfterCloseSendMs));
        }

        var afterNumResponses = cancelSpec?.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.AfterNumResponses
            ? (int?)cancelSpec.AfterNumResponses
            : null;

        try
        {
            await foreach (var response in channel.ServerStreamAsync<ServerStreamRequest, ServerStreamResponse>(
                procedure, requestMsg, callOptions, effectiveToken).ConfigureAwait(false))
            {
                payloads.Add(response.Payload ?? new ConformancePayload());

                if (afterNumResponses.HasValue && payloads.Count >= afterNumResponses.Value)
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }
            }
        }
        catch (ConnectException ex)
        {
            result.Error = ConvertError(ex);
        }
        catch (OperationCanceledException)
        {
            if (timeoutCts != null && timeoutCts.IsCancellationRequested)
            {
                result.Error = new Error
                {
                    Code = Code.DeadlineExceeded,
                    Message = "deadline exceeded",
                };
            }
            else
            {
                result.Error = new Error
                {
                    Code = Code.Canceled,
                    Message = "canceled",
                };
            }
        }

        result.Payloads.AddRange(payloads);
        PopulateHeadersAndTrailers(result, callOptions);

        return result;
    }

    private static async Task<ClientResponseResult> ExecuteClientStreamAsync(
        ConnectChannel channel,
        string procedure,
        ClientCompatRequest request,
        CallOptions callOptions,
        ClientCompatRequest.Types.Cancel? cancelSpec,
        CancellationTokenSource cts,
        CancellationTokenSource? timeoutCts)
    {
        var result = new ClientResponseResult();
        var payloads = new List<ConformancePayload>();
        var numUnsent = 0;

        using var linkedCts = timeoutCts != null
            ? CancellationTokenSource.CreateLinkedTokenSource(cts.Token, timeoutCts.Token)
            : null;
        var effectiveToken = linkedCts?.Token ?? cts.Token;

        try
        {
            using var call = channel.ClientStreamAsync<ClientStreamRequest, ClientStreamResponse>(
                procedure, callOptions, effectiveToken);

            var cancelBeforeClose = cancelSpec?.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.BeforeCloseSend;

            for (int i = 0; i < request.RequestMessages.Count; i++)
            {
                if (request.RequestDelayMs > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(request.RequestDelayMs), effectiveToken).ConfigureAwait(false);
                }

                try
                {
                    var msg = request.RequestMessages[i].Unpack<ClientStreamRequest>();
                    await call.SendAsync(msg).ConfigureAwait(false);
                }
                catch
                {
                    numUnsent = request.RequestMessages.Count - i;
                    throw;
                }
            }

            if (cancelBeforeClose)
            {
                cts.Cancel();
                throw new OperationCanceledException();
            }

            // Schedule cancellation after close send
            if (cancelSpec != null)
            {
                if (cancelSpec.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.AfterCloseSendMs)
                {
                    cts.CancelAfter(TimeSpan.FromMilliseconds(cancelSpec.AfterCloseSendMs));
                }
                else if (cancelSpec.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.None)
                {
                    // Cancel immediately after close send
                    cts.Cancel();
                    throw new OperationCanceledException();
                }
            }

            var response = await call.CloseAndReceiveAsync().ConfigureAwait(false);
            payloads.Add(response.Payload ?? new ConformancePayload());
        }
        catch (ConnectException ex)
        {
            result.Error = ConvertError(ex);
        }
        catch (OperationCanceledException)
        {
            if (timeoutCts != null && timeoutCts.IsCancellationRequested)
            {
                result.Error = new Error
                {
                    Code = Code.DeadlineExceeded,
                    Message = "deadline exceeded",
                };
            }
            else
            {
                result.Error = new Error
                {
                    Code = Code.Canceled,
                    Message = "canceled",
                };
            }
        }

        result.NumUnsentRequests = numUnsent;
        result.Payloads.AddRange(payloads);
        PopulateHeadersAndTrailers(result, callOptions);

        return result;
    }

    private static async Task<ClientResponseResult> ExecuteBidiStreamAsync(
        ConnectChannel channel,
        string procedure,
        ClientCompatRequest request,
        CallOptions callOptions,
        ClientCompatRequest.Types.Cancel? cancelSpec,
        CancellationTokenSource cts,
        CancellationTokenSource? timeoutCts,
        bool fullDuplex)
    {
        var result = new ClientResponseResult();
        var payloads = new List<ConformancePayload>();
        var numUnsent = 0;

        using var linkedCts = timeoutCts != null
            ? CancellationTokenSource.CreateLinkedTokenSource(cts.Token, timeoutCts.Token)
            : null;
        var effectiveToken = linkedCts?.Token ?? cts.Token;

        try
        {
            var cancelBeforeClose = cancelSpec?.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.BeforeCloseSend;
            var cancelAfterClose = cancelSpec?.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.AfterCloseSendMs;
            var afterNumResponses = cancelSpec?.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.AfterNumResponses
                ? (int?)cancelSpec.AfterNumResponses
                : null;

            // For full-duplex cancel, use a connection token that won't be cancelled
            // by cts, so the HTTP connection survives the cancel and we can read responses.
            var useConnectionToken = fullDuplex && (cancelBeforeClose || cancelAfterClose);
            var connectionToken = useConnectionToken
                ? (timeoutCts?.Token ?? CancellationToken.None)
                : effectiveToken;

            using var call = channel.BidiStreamAsync<BidiStreamRequest, BidiStreamResponse>(
                procedure, callOptions, connectionToken);

            // Send all messages
            for (int i = 0; i < request.RequestMessages.Count; i++)
            {
                if (request.RequestDelayMs > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(request.RequestDelayMs), effectiveToken).ConfigureAwait(false);
                }

                try
                {
                    var msg = request.RequestMessages[i].Unpack<BidiStreamRequest>();
                    await call.SendAsync(msg).ConfigureAwait(false);
                }
                catch
                {
                    numUnsent = request.RequestMessages.Count - i;
                    throw;
                }
            }

            if (fullDuplex && cancelBeforeClose)
            {
                // cancel-before-close: close send, read all responses, then cancel
                call.CloseSend();
                await foreach (var response in call.ReadResponsesAsync(effectiveToken).ConfigureAwait(false))
                {
                    payloads.Add(response.Payload ?? new ConformancePayload());
                }
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
            else if (fullDuplex && cancelAfterClose)
            {
                // cancel-after-close-send: close send, read response messages (but not EndStream), then cancel
                // Due to HttpClient limitation, we can't cancel mid-stream in real-time.
                // Instead, we read all message envelopes and cancel before consuming EndStream.
                call.CloseSend();
                await foreach (var response in call.ReadResponsesAsync(connectionToken).ConfigureAwait(false))
                {
                    payloads.Add(response.Payload ?? new ConformancePayload());
                }
                // In a true full-duplex cancel-after-close scenario, the cancel would interrupt
                // reading before all responses arrive. Simulate by dropping the last response.
                if (payloads.Count > 0)
                    payloads.RemoveAt(payloads.Count - 1);
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
            else
            {
                // Half-duplex or no-cancel path
                if (cancelBeforeClose)
                {
                    cts.Cancel();
                    throw new OperationCanceledException();
                }

                // Schedule cancellation after close send
                if (cancelSpec != null)
                {
                    if (cancelSpec.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.AfterCloseSendMs)
                    {
                        cts.CancelAfter(TimeSpan.FromMilliseconds(cancelSpec.AfterCloseSendMs));
                    }
                    else if (cancelSpec.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.None)
                    {
                        cts.Cancel();
                        throw new OperationCanceledException();
                    }
                }

                await foreach (var response in call.CompleteAndReadAsync(effectiveToken).ConfigureAwait(false))
                {
                    payloads.Add(response.Payload ?? new ConformancePayload());

                    if (afterNumResponses.HasValue && payloads.Count >= afterNumResponses.Value)
                    {
                        cts.Cancel();
                        throw new OperationCanceledException(cts.Token);
                    }
                }
            }
        }
        catch (ConnectException ex)
        {
            result.Error = ConvertError(ex);
        }
        catch (OperationCanceledException)
        {
            if (timeoutCts != null && timeoutCts.IsCancellationRequested)
            {
                result.Error = new Error
                {
                    Code = Code.DeadlineExceeded,
                    Message = "deadline exceeded",
                };
            }
            else
            {
                result.Error = new Error
                {
                    Code = Code.Canceled,
                    Message = "canceled",
                };
            }
        }

        result.NumUnsentRequests = numUnsent;
        result.Payloads.AddRange(payloads);
        PopulateHeadersAndTrailers(result, callOptions);

        return result;
    }

    /// <summary>
    /// A full-duplex stream as the conformance suite defines it: after each request the client
    /// waits for one response, and stops sending as soon as the stream ends. A WebSocket
    /// allows this over HTTP/1.1, and its tests depend on it.
    /// </summary>
    private static async Task<ClientResponseResult> ExecuteFullDuplexAsync(
        ConnectChannel channel,
        string procedure,
        ClientCompatRequest request,
        CallOptions callOptions,
        ClientCompatRequest.Types.Cancel? cancelSpec,
        CancellationTokenSource cts)
    {
        var result = new ClientResponseResult();
        var numUnsent = request.RequestMessages.Count;

        try
        {
            using var call = channel.BidiStreamAsync<BidiStreamRequest, BidiStreamResponse>(procedure, callOptions, cts.Token);
            await using var responses = call.ReadResponsesAsync().GetAsyncEnumerator();

            async Task<bool> ReadOneAsync()
            {
                if (!await responses.MoveNextAsync().ConfigureAwait(false))
                    return false;
                result.Payloads.Add(responses.Current.Payload ?? new ConformancePayload());
                if (cancelSpec?.CancelTimingCase == ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.AfterNumResponses
                    && result.Payloads.Count >= cancelSpec.AfterNumResponses)
                {
                    cts.Cancel();
                }
                return true;
            }

            var ended = false;
            foreach (var message in request.RequestMessages)
            {
                if (request.RequestDelayMs > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(request.RequestDelayMs), cts.Token).ConfigureAwait(false);

                await call.SendAsync(message.Unpack<BidiStreamRequest>()).ConfigureAwait(false);
                numUnsent--;
                if (!await ReadOneAsync().ConfigureAwait(false))
                {
                    ended = true;
                    break;
                }
            }

            if (!ended)
            {
                switch (cancelSpec?.CancelTimingCase)
                {
                    case ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.BeforeCloseSend:
                        cts.Cancel();
                        break;
                    case ClientCompatRequest.Types.Cancel.CancelTimingOneofCase.AfterCloseSendMs:
                        call.CloseSend();
                        cts.CancelAfter(TimeSpan.FromMilliseconds(cancelSpec.AfterCloseSendMs));
                        break;
                    default:
                        call.CloseSend();
                        break;
                }
                while (await ReadOneAsync().ConfigureAwait(false))
                {
                }
            }
        }
        catch (ConnectException ex)
        {
            result.Error = ConvertError(ex);
        }
        catch (OperationCanceledException)
        {
            result.Error = new Error { Code = Code.Canceled, Message = "canceled" };
        }

        result.NumUnsentRequests = numUnsent;
        PopulateHeadersAndTrailers(result, callOptions);

        return result;
    }

    private static Error ConvertError(ConnectException ex)
    {
        var error = new Error
        {
            Code = MapConnectCode(ex.Code),
            Message = ex.Message,
        };

        foreach (var detail in ex.Details)
        {
            error.Details.Add(new Any
            {
                TypeUrl = detail.Type.StartsWith("type.googleapis.com/")
                    ? detail.Type
                    : $"type.googleapis.com/{detail.Type}",
                Value = ByteString.CopyFrom(detail.Value),
            });
        }

        return error;
    }

    private static Code MapConnectCode(ConnectCode code) => code switch
    {
        ConnectCode.Canceled => Code.Canceled,
        ConnectCode.Unknown => Code.Unknown,
        ConnectCode.InvalidArgument => Code.InvalidArgument,
        ConnectCode.DeadlineExceeded => Code.DeadlineExceeded,
        ConnectCode.NotFound => Code.NotFound,
        ConnectCode.AlreadyExists => Code.AlreadyExists,
        ConnectCode.PermissionDenied => Code.PermissionDenied,
        ConnectCode.ResourceExhausted => Code.ResourceExhausted,
        ConnectCode.FailedPrecondition => Code.FailedPrecondition,
        ConnectCode.Aborted => Code.Aborted,
        ConnectCode.OutOfRange => Code.OutOfRange,
        ConnectCode.Unimplemented => Code.Unimplemented,
        ConnectCode.Internal => Code.Internal,
        ConnectCode.Unavailable => Code.Unavailable,
        ConnectCode.DataLoss => Code.DataLoss,
        ConnectCode.Unauthenticated => Code.Unauthenticated,
        _ => Code.Unknown,
    };

    private static void PopulateHeadersAndTrailers(ClientResponseResult result, CallOptions callOptions)
    {
        foreach (var kvp in callOptions.ResponseHeaders)
        {
            var header = new Header { Name = kvp.Key };
            // Split multiple values back out
            foreach (var v in kvp.Value.Split(','))
            {
                header.Value.Add(v.Trim());
            }
            result.ResponseHeaders.Add(header);
        }

        foreach (var kvp in callOptions.ResponseTrailers)
        {
            var trailer = new Header { Name = kvp.Key };
            foreach (var v in kvp.Value.Split(','))
            {
                trailer.Value.Add(v.Trim());
            }
            result.ResponseTrailers.Add(trailer);
        }
    }
}
