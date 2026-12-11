using System;
using System.Collections.Generic;
using System.Text;
using ConnectNet.Pooling;
using Xunit;

namespace ConnectNet.Tests;

public class ConnectWebSocketTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Theory]
    [InlineData("M[]", true, true, 'M')]
    [InlineData("M[]", true, false, 'M')]
    [InlineData("B{}", true, true, 'B')]
    [InlineData("B", false, false, 'B')]
    [InlineData("C", true, false, 'C')]
    [InlineData("S{}", true, true, 'S')]
    public void ReadMarker_AcceptsAMarkerInItsFrameType(string message, bool textFrame, bool textCodec, char expected)
    {
        Assert.Equal((byte)expected, ConnectWebSocket.ReadMarker(Utf8(message), textFrame, textCodec));
    }

    [Theory]
    [InlineData("", true, true, "empty message")]
    [InlineData("X", true, true, "unknown marker 0x58")]
    [InlineData("B{}", false, true, "B message in a binary frame, expected a text frame")]
    [InlineData("B", true, false, "B message in a text frame, expected a binary frame")]
    [InlineData("M[]", false, false, "M message in a binary frame, expected a text frame")]
    [InlineData("C", false, false, "C message in a binary frame, expected a text frame")]
    [InlineData("Cx", true, true, "C message has a payload")]
    [InlineData("M", true, true, "M message has no payload")]
    [InlineData("S", true, true, "S message has no payload")]
    public void ReadMarker_RejectsWhatTheProtocolForbids(string message, bool textFrame, bool textCodec, string reason)
    {
        var ex = Assert.Throws<ConnectWebSocketProtocolException>(
            () => ConnectWebSocket.ReadMarker(Utf8(message), textFrame, textCodec));
        Assert.Equal(ConnectCode.Internal, ex.Code);
        Assert.Equal("protocol error: " + reason, ex.Message);
    }

    [Fact]
    public void ReadMetadata_TrimsValuesAndJoinsTheValuesOfAKey()
    {
        var metadata = ConnectWebSocket.ReadMetadata(
            Utf8("[[\"acme-tenant\", \" tenant-42\\t\"], [\"x-custom\", \"foo\", \"bar\"], [\"x-empty\", \"\"], [\"x-tab\", \"a\\tb\"]]"),
            fromClient: true);

        Assert.Equal(new[]
        {
            new KeyValuePair<string, string>("acme-tenant", "tenant-42"),
            new KeyValuePair<string, string>("x-custom", "foo,bar"),
            new KeyValuePair<string, string>("x-empty", ""),
            new KeyValuePair<string, string>("x-tab", "a\tb"),
        }, metadata);
    }

    [Fact]
    public void ReadMetadata_LeavesDecodingBinaryValuesToTheApplication()
    {
        var metadata = ConnectWebSocket.ReadMetadata(Utf8("[[\"x-data-bin\", \" not base64! \"]]"), fromClient: true);

        Assert.Equal("not base64!", Assert.Single(metadata).Value);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[")]
    [InlineData("[] []")]
    [InlineData("[\"x-test\"]")]
    [InlineData("[[]]")]
    [InlineData("[[\"x-test\"]]")]
    [InlineData("[[\"x-test\", 1]]")]
    [InlineData("[[\"x-test\", null]]")]
    [InlineData("[[\"x-test\", [\"a\"]]]")]
    [InlineData("[[\"x-test\", \"a\"], [\"x-test\", \"b\"]]")]
    [InlineData("[[\"\", \"a\"]]")]
    [InlineData("[[\"X-Test\", \"a\"]]")]
    [InlineData("[[\"x test\", \"a\"]]")]
    [InlineData("[[\"x-test\", \"a\\nb\"]]")]
    [InlineData("[[\"x-test\", \"café\"]]")]
    [InlineData("[[\"x-data-bin\", \"a\\r\\nb\"]]")]
    [InlineData("[[\"x-data-bin\", \"\\u0000\"]]")]
    [InlineData("[[\"x-data-bin\", \"café\"]]")]
    [InlineData("[[\"x-data-bin\", \"AQID\", \"a\\nb\"]]")]
    public void ReadMetadata_RejectsMalformedMetadata(string payload)
    {
        Assert.Throws<ConnectWebSocketProtocolException>(() => ConnectWebSocket.ReadMetadata(Utf8(payload), fromClient: true));
    }

    [Theory]
    [InlineData("cookie")]
    [InlineData("host")]
    [InlineData("origin")]
    [InlineData("content-type")]
    [InlineData("content-encoding")]
    [InlineData("connect-timeout-ms")]
    [InlineData("connect-anything")]
    [InlineData("sec-websocket-protocol")]
    [InlineData("proxy-authorization")]
    [InlineData("x-http-method-override")]
    public void ReadMetadata_RejectsReservedKeysFromAClientOnly(string key)
    {
        var payload = Utf8($"[[\"{key}\", \"a\"]]");

        Assert.Throws<ConnectWebSocketProtocolException>(() => ConnectWebSocket.ReadMetadata(payload, fromClient: true));
        Assert.Equal(key, Assert.Single(ConnectWebSocket.ReadMetadata(payload, fromClient: false)).Key);
    }

    [Theory]
    [InlineData("authorization")]
    [InlineData("forwarded")]
    [InlineData("x-forwarded-host")]
    [InlineData("x-real-ip")]
    public void IsReservedRequestKey_LeavesOrdinaryHeadersToTheAllowList(string key)
    {
        Assert.False(ConnectWebSocket.IsReservedRequestKey(key));
    }

    [Fact]
    public void WriteMetadata_RoundTrips()
    {
        var metadata = new List<KeyValuePair<string, string>>
        {
            new("authorization", "Bearer a+b/c=="),
            new("x-quote", "say \"hi\""),
        };

        using var buffer = new ArrayPoolBufferWriter();
        ConnectWebSocket.WriteMetadata(buffer, metadata);

        Assert.Equal((byte)'M', buffer.WrittenSpan[0]);
        Assert.Equal(metadata, ConnectWebSocket.ReadMetadata(buffer.WrittenSpan.Slice(1), fromClient: true));
    }

    [Fact]
    public void WriteMetadata_WithoutEntries_IsAnEmptyArray()
    {
        using var buffer = new ArrayPoolBufferWriter();
        ConnectWebSocket.WriteMetadata(buffer, Array.Empty<KeyValuePair<string, string>>());

        Assert.Equal("M[]", Encoding.UTF8.GetString(buffer.WrittenSpan));
    }
}
