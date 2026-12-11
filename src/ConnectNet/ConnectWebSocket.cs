using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;

namespace ConnectNet;

/// <summary>
/// A violation of the WebSocket streaming rules by the peer. It ends the stream: a server
/// closes with 1002 after reporting it, a client with 3102.
/// </summary>
internal sealed class ConnectWebSocketProtocolException : ConnectException
{
    public ConnectWebSocketProtocolException(string message, ConnectCode code = ConnectCode.Internal)
        : base(code, "protocol error: " + message)
    {
    }
}

/// <summary>
/// The parts of Connect's WebSocket streaming that a client and a server share: one RPC per
/// connection, each WebSocket message a one-byte marker followed by its payload.
/// </summary>
internal static class ConnectWebSocket
{
    internal const string SubprotocolPrefix = "connectrpc.1+";
    internal const string TimeoutQueryParameter = "connect-timeout-ms";

    internal const byte MarkerMetadata = (byte)'M';
    internal const byte MarkerBody = (byte)'B';
    internal const byte MarkerClientEnd = (byte)'C';
    internal const byte MarkerServerEnd = (byte)'S';

    /// <summary>The close code a client sends for any failure on its side.</summary>
    internal const int ClientErrorCloseStatus = 3102;

    /// <summary>
    /// Bound on an M payload. Metadata stands in for HTTP headers, so the message size limit,
    /// which may be unlimited, does not apply to it.
    /// </summary>
    internal const int MaxMetadataBytes = 1 << 20;

    private static readonly JsonWriterOptions MetadataWriterOptions = new() { SkipValidation = true };

    /// <summary>B messages travel in text frames for a text codec, in binary frames otherwise.</summary>
    internal static bool IsTextCodec(ICodec codec) => codec.Name == "json";

    /// <summary>
    /// Returns the marker of a reassembled message after checking it against the frame type
    /// and the payload rules. The payload is everything after the first byte.
    /// </summary>
    internal static byte ReadMarker(ReadOnlySpan<byte> message, bool textFrame, bool textCodec)
    {
        if (message.IsEmpty)
            throw new ConnectWebSocketProtocolException("empty message");

        var marker = message[0];
        switch (marker)
        {
            case MarkerBody:
                if (textFrame != textCodec)
                {
                    throw new ConnectWebSocketProtocolException(
                        $"B message in a {FrameName(textFrame)} frame, expected a {FrameName(textCodec)} frame");
                }
                break;
            case MarkerMetadata:
            case MarkerServerEnd:
            case MarkerClientEnd:
                if (!textFrame)
                    throw new ConnectWebSocketProtocolException($"{(char)marker} message in a binary frame, expected a text frame");
                if (marker == MarkerClientEnd && message.Length > 1)
                    throw new ConnectWebSocketProtocolException("C message has a payload");
                if (marker != MarkerClientEnd && message.Length == 1)
                    throw new ConnectWebSocketProtocolException($"{(char)marker} message has no payload");
                break;
            default:
                throw new ConnectWebSocketProtocolException($"unknown marker 0x{marker:x2}");
        }
        return marker;
    }

    private static string FrameName(bool text) => text ? "text" : "binary";

    /// <summary>
    /// Writes an M message. Each entry must already satisfy <see cref="IsMetadataKey"/> and
    /// <see cref="IsMetadataValue"/>.
    /// </summary>
    internal static void WriteMetadata(IBufferWriter<byte> destination, IReadOnlyList<KeyValuePair<string, string>> metadata)
    {
        var marker = destination.GetSpan(1);
        marker[0] = MarkerMetadata;
        destination.Advance(1);

        using var writer = new Utf8JsonWriter(destination, MetadataWriterOptions);
        writer.WriteStartArray();
        foreach (var entry in metadata)
        {
            writer.WriteStartArray();
            writer.WriteStringValue(entry.Key);
            writer.WriteStringValue(entry.Value);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        writer.Flush();
    }

    /// <summary>
    /// Parses the payload of an M message: a JSON array of <c>[key, value, ...]</c> string
    /// arrays. Values are trimmed, and the values of one key are joined with commas, as
    /// repeated HTTP headers are. A client may not send a reserved key.
    /// </summary>
    internal static List<KeyValuePair<string, string>> ReadMetadata(ReadOnlySpan<byte> payload, bool fromClient)
    {
        var entries = new List<KeyValuePair<string, string>>();
        HashSet<string>? keys = null;
        try
        {
            var reader = new Utf8JsonReader(payload);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                throw new ConnectWebSocketProtocolException("M message is not an array of string arrays");

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartArray)
                    throw new ConnectWebSocketProtocolException("M message entry is not an array");

                string? key = null;
                string? value = null;
                List<string>? more = null;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.String)
                        throw new ConnectWebSocketProtocolException("M message entry has an element that is not a string");
                    var element = reader.GetString()!;
                    if (key == null)
                        key = element;
                    else if (value == null)
                        value = TrimValue(element);
                    else
                        (more ??= new List<string>()).Add(TrimValue(element));
                }
                if (key == null || value == null)
                    throw new ConnectWebSocketProtocolException("M message entry needs a key and at least one value");

                ValidateKey(key, fromClient);
                if (!IsMetadataValue(value))
                    throw new ConnectWebSocketProtocolException($"M message value for key \"{key}\" is not a valid header value");
                if (more != null)
                {
                    foreach (var next in more)
                    {
                        if (!IsMetadataValue(next))
                            throw new ConnectWebSocketProtocolException($"M message value for key \"{key}\" is not a valid header value");
                        value += "," + next;
                    }
                }

                if (!(keys ??= new HashSet<string>(StringComparer.Ordinal)).Add(key))
                    throw new ConnectWebSocketProtocolException($"M message has key \"{key}\" more than once");
                entries.Add(new KeyValuePair<string, string>(key, value));
            }

            if (reader.TokenType != JsonTokenType.EndArray || reader.Read())
                throw new ConnectWebSocketProtocolException("M message is not an array of string arrays");
        }
        catch (Exception ex) when (ex is JsonException || ex is InvalidOperationException)
        {
            throw new ConnectWebSocketProtocolException("M message is not valid JSON: " + ex.Message);
        }
        return entries;
    }

    private static void ValidateKey(string key, bool fromClient)
    {
        if (key.Length == 0)
            throw new ConnectWebSocketProtocolException("M message has an empty key");
        if (!IsMetadataKey(key))
            throw new ConnectWebSocketProtocolException($"M message key \"{key}\" is not a lower-case header name");
        if (fromClient && IsReservedRequestKey(key))
            throw new ConnectWebSocketProtocolException($"M message key \"{key}\" is reserved");
    }

    /// <summary>A metadata key is a lower-case HTTP token (RFC 9110 section 5.6.2).</summary>
    internal static bool IsMetadataKey(string key)
    {
        if (key.Length == 0)
            return false;
        foreach (var c in key)
        {
            var token = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || "!#$%&'*+-.^_`|~".IndexOf(c) >= 0;
            if (!token)
                return false;
        }
        return true;
    }

    /// <summary>
    /// A metadata value holds horizontal tab, space, and visible ASCII; it may be empty. That
    /// is what an HTTP header can hold, so metadata never carries a value HTTP would not. The
    /// value of a <c>-bin</c> key is base64 text and falls under the same rule; decoding it is
    /// left to the application, as on HTTP.
    /// </summary>
    internal static bool IsMetadataValue(string value)
    {
        foreach (var c in value)
        {
            if (c != '\t' && (c < ' ' || c > '~'))
                return false;
        }
        return true;
    }

    internal static string TrimValue(string value) => value.Trim(' ', '\t');

    /// <summary>
    /// The request keys a client may never send in M: the header names a browser forbids
    /// scripts to set, and the ones this protocol controls.
    /// </summary>
    internal static bool IsReservedRequestKey(string key)
    {
        if (key.StartsWith("connect-", StringComparison.Ordinal)
            || key.StartsWith("proxy-", StringComparison.Ordinal)
            || key.StartsWith("sec-", StringComparison.Ordinal))
        {
            return true;
        }

        switch (key)
        {
            case "accept-charset":
            case "accept-encoding":
            case "access-control-request-headers":
            case "access-control-request-method":
            case "connection":
            case "content-length":
            case "cookie":
            case "cookie2":
            case "date":
            case "dnt":
            case "expect":
            case "host":
            case "keep-alive":
            case "origin":
            case "referer":
            case "set-cookie":
            case "te":
            case "trailer":
            case "transfer-encoding":
            case "upgrade":
            case "via":
            case "x-http-method":
            case "x-http-method-override":
            case "x-method-override":
            case "content-type":
            case "content-encoding":
                return true;
            default:
                return false;
        }
    }
}
