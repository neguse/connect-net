using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.IO.Pipelines;
using System.Threading.Tasks;
using ConnectNet.Pooling;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace ConnectNet.Server;

/// <summary>
/// Shared protocol-level helpers for the Connect server handlers: strict content-type
/// parsing, Accept-Encoding negotiation with q-values, and bounded timeout handling.
/// </summary>
internal static class ConnectServerProtocol
{
    private const string UnaryPrefix = "application/";
    private const string StreamingPrefix = "application/connect+";

    /// <summary>
    /// Strict Content-Type match: the media type must equal <paramref name="expected"/>
    /// exactly (ignoring case and the parameters that do not select a codec). Unlike a StartsWith check this
    /// rejects e.g. <c>application/protobuf</c> when <c>application/proto</c> is expected.
    /// </summary>
    internal static bool MatchesContentType(string? contentType, string expected)
    {
        if (string.IsNullOrEmpty(contentType))
            return false;
        return ConnectContentType.Canonicalize(contentType!).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves the codec for a request by strictly parsing the Content-Type header.
    /// Returns null when the content type is missing, malformed, uses the wrong framing
    /// for the method type, or names a codec that is not registered. Callers must
    /// respond with 415 in that case — never fall back to a default codec.
    /// </summary>
    internal static ICodec? ResolveCodec(string? contentType, ConnectCodecRegistry registry, ConnectMethodType methodType)
    {
        if (string.IsNullOrEmpty(contentType))
            return null;

        var mediaType = ConnectContentType.Canonicalize(contentType!);
        var streaming = methodType != ConnectMethodType.Unary;

        if (streaming)
        {
            if (!mediaType.StartsWith(StreamingPrefix, StringComparison.OrdinalIgnoreCase))
                return null;
            return registry.Get(mediaType.Substring(StreamingPrefix.Length));
        }

        if (!mediaType.StartsWith(UnaryPrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var codecName = mediaType.Substring(UnaryPrefix.Length);
        // A streaming content type on a unary method is invalid framing.
        if (codecName.StartsWith("connect+", StringComparison.OrdinalIgnoreCase))
            return null;
        return registry.Get(codecName);
    }

    /// <summary>
    /// Builds the Accept-Post header value advertising the content types this server
    /// accepts for the given method type.
    /// </summary>
    internal static string BuildAcceptPost(ConnectCodecRegistry registry, ConnectMethodType methodType)
    {
        var prefix = methodType != ConnectMethodType.Unary ? StreamingPrefix : UnaryPrefix;
        return string.Join(", ", registry.Names.OrderBy(name => name, StringComparer.Ordinal)
            .Select(name => prefix + name));
    }

    /// <summary>
    /// Joins the compressor registry's supported names for use in Accept-Encoding /
    /// Connect-Accept-Encoding response headers.
    /// </summary>
    internal static string SupportedEncodings(ConnectCompressorRegistry? registry)
        => registry == null ? "identity" : string.Join(", ", registry.SupportedNames);

    /// <summary>
    /// Selects a response compressor from an Accept-Encoding style header, honoring
    /// q-values: entries with q=0 are explicitly unacceptable and must not be chosen.
    /// </summary>
    private static readonly Func<object, IDictionary<string, string>> CopyRequestHeaders = source =>
    {
        var headers = (IHeaderDictionary)source;
        var copy = new Dictionary<string, string>(headers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            copy[header.Key] = header.Value.ToString();
        }
        return copy;
    };

    internal static ConnectContext CreateContext(HttpRequest request, long? timeoutMs, CancellationToken ct)
        => new(request.Headers, CopyRequestHeaders, ct) { Timeout = ToTimeout(timeoutMs) };

    internal static TimeSpan? ToTimeout(long? timeoutMs)
        => timeoutMs is long ms ? TimeSpan.FromMilliseconds(ms) : null;

    internal static int CompressMinBytes(ConnectServerOptions? options)
        => options?.CompressMinBytes ?? ConnectServerOptions.DefaultCompressMinBytes;

    /// <summary>
    /// Returns the compressed form of <paramref name="message"/>, or null when it should go out
    /// plain: below <paramref name="minBytes"/>, or when compression did not shrink it. The
    /// protocol allows either per message for envelopes and per response for unary bodies.
    /// </summary>
    internal static ArrayPoolBufferWriter? TryCompress(ICompressor compressor, ReadOnlyMemory<byte> message, int minBytes)
    {
        if (message.Length < minBytes)
            return null;

        var compressed = new ArrayPoolBufferWriter();
        try
        {
            compressor.Compress(message, compressed);
            if (compressed.WrittenMemory.Length < message.Length)
                return compressed;
        }
        catch
        {
            compressed.Dispose();
            throw;
        }
        compressed.Dispose();
        return null;
    }

    /// <summary>
    /// Writes one message as a single envelope and flushes it to the client. Protobuf knows its
    /// size up front, so a message that will not be compressed skips the intermediate buffer.
    /// </summary>
    internal static Task WriteResponseEnvelopeAsync(PipeWriter writer, ICodec codec, IMessage message, ICompressor? compressor, int minBytes, CancellationToken ct)
    {
        WriteResponseEnvelope(writer, codec, message, compressor, minBytes);
        return Envelope.FlushAsync(writer, ct);
    }

    // Synchronous so that a pooled buffer goes back before the flush can move this call to
    // another thread, where returning it would miss ArrayPool's per-thread cache.
    private static void WriteResponseEnvelope(PipeWriter writer, ICodec codec, IMessage message, ICompressor? compressor, int minBytes)
    {
        var size = message.CalculateSize();
        if (codec is ProtobufCodec && (compressor == null || size < minBytes))
        {
            Envelope.WriteHeader(writer, 0x00, size);
            codec.Serialize(message, writer);
            return;
        }

        using var buffer = new ArrayPoolBufferWriter(size * 2 + 16);
        codec.Serialize(message, buffer);
        using var compressed = compressor == null ? null : TryCompress(compressor, buffer.WrittenMemory, minBytes);
        if (compressed != null)
        {
            Envelope.Write(writer, Envelope.FlagCompressed, compressed.WrittenSpan);
        }
        else
        {
            Envelope.Write(writer, 0x00, buffer.WrittenSpan);
        }
    }

    internal static ICompressor? NegotiateResponseCompression(StringValues acceptEncoding, ConnectCompressorRegistry? registry, ConnectServerOptions? options)
        => CompressMinBytes(options) == int.MaxValue ? null : NegotiateCompression(acceptEncoding, registry);

    internal static ICompressor? NegotiateCompression(StringValues acceptEncoding, ConnectCompressorRegistry? registry)
    {
        if (registry == null || acceptEncoding.Count == 0)
            return null;

        HashSet<string>? accepted = null;
        var wildcard = false;

        foreach (var headerValue in acceptEncoding)
        {
            if (string.IsNullOrEmpty(headerValue))
                continue;
            foreach (var entry in headerValue!.Split(','))
            {
                var token = entry;
                var q = 1.0;
                var semi = entry.IndexOf(';');
                if (semi >= 0)
                {
                    token = entry.Substring(0, semi);
                    foreach (var param in entry.Substring(semi + 1).Split(';'))
                    {
                        var trimmed = param.Trim();
                        if (trimmed.StartsWith("q=", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!double.TryParse(trimmed.Substring(2), NumberStyles.Float, CultureInfo.InvariantCulture, out q))
                                q = 0; // malformed q-value: treat as unacceptable
                            break;
                        }
                    }
                }

                var name = token.Trim();
                if (name.Length == 0 || q <= 0)
                    continue;
                if (name == "*")
                {
                    wildcard = true;
                    continue;
                }
                accepted ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                accepted.Add(name);
            }
        }

        foreach (var name in registry.SupportedNames)
        {
            if (wildcard || (accepted != null && accepted.Contains(name)))
                return registry.Get(name);
        }
        return null;
    }

    /// <summary>
    /// Returns true when the Connect-Protocol-Version requirement is satisfied. The
    /// header is only enforced when <see cref="ConnectServerOptions.RequireConnectProtocolHeader"/>
    /// is enabled, matching connect-go's opt-in behavior.
    /// </summary>
    internal static bool ProtocolVersionSatisfied(HttpRequest request, ConnectServerOptions? options)
    {
        if (options == null || !options.RequireConnectProtocolHeader)
            return true;
        return request.Headers.TryGetValue("Connect-Protocol-Version", out var version) && version == "1";
    }

    /// <summary>
    /// Largest value <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> accepts,
    /// in milliseconds. Larger client-supplied timeouts are clamped rather than allowed
    /// to throw <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    private const long MaxCancelAfterMs = uint.MaxValue - 2;

    /// <summary>
    /// Reads a Connect timeout: absent, or 1 to 10 ASCII digits of milliseconds. Returns false
    /// with the error to report when the value is malformed (InvalidArgument) or zero, whose
    /// deadline has already passed (DeadlineExceeded); the handler must not run in either case.
    /// </summary>
    internal static bool TryReadTimeout(StringValues value, out long? timeoutMs, out ConnectException? error)
    {
        timeoutMs = null;
        error = null;
        if (value.Count == 0)
            return true;

        var text = value.Count == 1 ? value[0] ?? "" : value.ToString();
        if (text.Length == 0 || text.Length > 10)
        {
            error = new ConnectException(ConnectCode.InvalidArgument, $"invalid timeout \"{text}\": expected 1 to 10 digits");
            return false;
        }

        long parsed = 0;
        foreach (var c in text)
        {
            if (c < '0' || c > '9')
            {
                error = new ConnectException(ConnectCode.InvalidArgument, $"invalid timeout \"{text}\": expected 1 to 10 digits");
                return false;
            }
            parsed = parsed * 10 + (c - '0');
        }

        if (parsed == 0)
        {
            error = new ConnectException(ConnectCode.DeadlineExceeded, "timeout is zero");
            return false;
        }
        timeoutMs = parsed;
        return true;
    }

    /// <summary>
    /// Starts a linked timeout CTS for <paramref name="timeoutMs"/>, clamped to
    /// <see cref="ConnectServerOptions.MaxTimeoutMs"/> (when set). Returns null (and leaves
    /// <paramref name="ct"/> untouched) when there is no timeout.
    /// </summary>
    internal static CancellationTokenSource? StartTimeout(
        long? timeoutMs,
        ConnectServerOptions? options,
        ref CancellationToken ct)
    {
        if (timeoutMs is not long ms)
            return null;

        var maxTimeout = options?.MaxTimeoutMs ?? 0;
        if (maxTimeout > 0 && ms > maxTimeout)
            ms = maxTimeout;
        if (ms > MaxCancelAfterMs)
            ms = MaxCancelAfterMs;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(ms));
        ct = cts.Token;
        return cts;
    }

    /// <summary>
    /// Reads the request body into a byte array, refusing bodies larger than
    /// <paramref name="maxBytes"/>. Returns null when the limit is exceeded.
    /// Used by the hand-rolled health and reflection endpoints.
    /// </summary>
    internal static async System.Threading.Tasks.Task<byte[]?> ReadBodyWithLimitAsync(
        HttpRequest request, int maxBytes, CancellationToken ct)
    {
        using var ms = new System.IO.MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await request.Body.ReadAsync(buffer, ct);
            if (read == 0)
                break;
            if (ms.Length + read > maxBytes)
                return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }
}
