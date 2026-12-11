using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using ConnectNet;
using ConnectNet.Client;
using ConnectNet.Server;
using ConnectNet.Tests.Proto;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using ConnectNet.Pooling;

namespace ConnectNet.Tests;

public class JsonCodecTests
{
    private readonly JsonCodec _codec = new();

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static bool Accepts(Func<object> parse)
    {
        try
        {
            parse();
            return true;
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException || ex is InvalidJsonException || ex is FormatException)
        {
            return false;
        }
    }

    // DescriptorProto, Struct, Value and Any have no generated JSON code, so Google.Protobuf
    // parses them. The parser a server calls takes the message type as a MessageParser.

    [Theory]
    [InlineData(10, true)]
    [InlineData(40, false)]
    [InlineData(90, false)]
    [InlineData(200, false)]
    public void MessageWithoutGeneratedJson_IsHeldToTheRecursionLimit(int depth, bool accepted)
    {
        var json = Utf8(string.Concat(Enumerable.Repeat("{\"nestedType\":[", depth)) + "{}" + string.Concat(Enumerable.Repeat("]}", depth)));

        Assert.Equal(accepted, Accepts(() => _codec.Deserialize<DescriptorProto>(json)));
        Assert.Equal(accepted, Accepts(() => _codec.Deserialize(json, DescriptorProto.Parser)));
    }

    [Fact]
    public void MessageWithoutGeneratedJson_IsAcceptedToTheSameDepthHoweverItIsParsed()
    {
        for (int depth = 1; depth <= 120; depth++)
        {
            var messages = Utf8(string.Concat(Enumerable.Repeat("{\"nestedType\":[", depth)) + "{}" + string.Concat(Enumerable.Repeat("]}", depth)));
            Assert.Equal(
                Accepts(() => _codec.Deserialize<DescriptorProto>(messages)),
                Accepts(() => _codec.Deserialize(messages, DescriptorProto.Parser)));

            var objects = Utf8(string.Concat(Enumerable.Repeat("{\"a\":", depth)) + "1" + new string('}', depth));
            Assert.Equal(
                Accepts(() => _codec.Deserialize<Struct>(objects)),
                Accepts(() => _codec.Deserialize(objects, Struct.Parser)));

            var arrays = Utf8(new string('[', depth) + new string(']', depth));
            Assert.Equal(
                Accepts(() => _codec.Deserialize<Value>(arrays)),
                Accepts(() => _codec.Deserialize(arrays, Value.Parser)));
        }
    }

    [Fact]
    public void MessageWithoutGeneratedJson_IgnoresUnknownFields()
    {
        var json = Utf8("{\"name\":\"a\",\"notAField\":{\"x\":[1]}}");

        Assert.Equal("a", _codec.Deserialize<DescriptorProto>(json).Name);
        Assert.Equal("a", ((DescriptorProto)_codec.Deserialize(json, DescriptorProto.Parser)).Name);
    }

    [Fact]
    public void MessageWithoutGeneratedJson_ResolvesAnyThroughTheCodecsRegistry()
    {
        var codec = new JsonCodec(TypeRegistry.FromMessages(HelloRequest.Descriptor));
        var json = Utf8("{\"@type\":\"type.googleapis.com/" + HelloRequest.Descriptor.FullName + "\",\"name\":\"a\"}");

        Assert.Equal("a", codec.Deserialize<Any>(json).Unpack<HelloRequest>().Name);
        Assert.Equal("a", ((Any)codec.Deserialize(json, Any.Parser)).Unpack<HelloRequest>().Name);
    }

    [Fact]
    public void AnyOfATypeTheRegistryDoesNotHold_IsAFormatError()
    {
        var json = Utf8("{\"@type\":\"type.googleapis.com/not.Registered\",\"name\":\"a\"}");

        Assert.Throws<FormatException>(() => _codec.Deserialize<Any>(json));
        Assert.Throws<FormatException>(() => _codec.Deserialize(json, Any.Parser));

        // A message with generated JSON code reports it the same way.
        var inAField = Utf8("{\"any\":{\"@type\":\"type.googleapis.com/not.Registered\",\"name\":\"a\"}}");
        Assert.Throws<FormatException>(() => _codec.Deserialize<WellKnown>(inAField));
        Assert.Throws<FormatException>(() => _codec.Deserialize(inAField, WellKnown.Parser));
    }

    public static TheoryData<byte[]> InvalidUtf8 => new()
    {
        new byte[] { 0xFF },
        new byte[] { 0xC0, 0x80 },
        new byte[] { 0xED, 0xA0, 0x80 },
        new byte[] { 0xE3, 0x81 },
        new byte[] { 0xF4, 0x90, 0x80, 0x80 },
    };

    [Theory]
    [MemberData(nameof(InvalidUtf8))]
    public void MessageWithoutGeneratedJson_InvalidUtf8_IsAFormatError(byte[] text)
    {
        var json = new byte[text.Length + 2];
        json[0] = (byte)'"';
        text.CopyTo(json, 1);
        json[^1] = (byte)'"';

        Assert.Throws<FormatException>(() => _codec.Deserialize<Value>(json));
        Assert.Throws<FormatException>(() => _codec.Deserialize(json, Value.Parser));
    }

    [Fact]
    public void MessageWithoutGeneratedJson_ReadsTextOutsideAscii()
    {
        var json = Utf8("\"caf\u00e9 \ud83d\ude00 日本語\"");

        Assert.Equal("caf\u00e9 \ud83d\ude00 日本語", _codec.Deserialize<Value>(json).StringValue);
        Assert.Equal("caf\u00e9 \ud83d\ude00 日本語", ((Value)_codec.Deserialize(json, Value.Parser)).StringValue);
    }

    [Fact]
    public void Name_ReturnsJson()
    {
        Assert.Equal("json", _codec.Name);
    }

    [Fact]
    public void Serialize_RoundTrips()
    {
        var request = new HelloRequest { Name = "test" };
        var bytes = _codec.SerializeToArray(request);
        var deserialized = _codec.Deserialize<HelloRequest>(bytes);
        Assert.Equal("test", deserialized.Name);
    }

    [Fact]
    public void Serialize_ProducesValidJson()
    {
        var request = new HelloRequest { Name = "world" };
        var bytes = _codec.SerializeToArray(request);
        var json = Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"name\"", json);
        Assert.Contains("world", json);
    }

    [Fact]
    public void Serialize_EmptyMessage_RoundTrips()
    {
        var request = new HelloRequest();
        var bytes = _codec.SerializeToArray(request);
        var deserialized = _codec.Deserialize<HelloRequest>(bytes);
        Assert.Equal("", deserialized.Name);
    }

    [Fact]
    public void Deserialize_WithMessageParser_RoundTrips()
    {
        var request = new HelloRequest { Name = "parser-test" };
        var bytes = _codec.SerializeToArray(request);
        var deserialized = _codec.Deserialize(bytes, HelloRequest.Parser);
        Assert.IsType<HelloRequest>(deserialized);
        Assert.Equal("parser-test", ((HelloRequest)deserialized).Name);
    }

    // --- E2E tests ---

    private (TestServer server, ConnectChannel channel) CreateSetup(ICodec? clientCodec = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddConnectServices();
        builder.Services.AddSingleton<JsonTestGreeterService>();
        var app = builder.Build();
        app.MapConnectService<JsonTestGreeterService>(JsonTestGreeterServiceDefinition.Instance);
        app.Start();

        var server = app.GetTestServer();
        var httpClient = server.CreateClient();
        var channel = ConnectChannel.ForAddress(server.BaseAddress.ToString(), new() { HttpClient = httpClient, Codec = clientCodec });
        return (server, channel);
    }

    [Fact]
    public async Task Unary_JsonContentType_Success()
    {
        var (server, channel) = CreateSetup(new JsonCodec());
        using (server)
        {
            var response = await channel.UnaryAsync<HelloRequest, HelloResponse>(
                "/example.GreeterService/SayHello",
                new HelloRequest { Name = "JSON" });
            Assert.Equal("Hello JSON", response.Message);
        }
    }

    [Fact]
    public async Task Unary_ProtoContentType_StillWorks()
    {
        var (server, channel) = CreateSetup(new ProtobufCodec());
        using (server)
        {
            var response = await channel.UnaryAsync<HelloRequest, HelloResponse>(
                "/example.GreeterService/SayHello",
                new HelloRequest { Name = "Proto" });
            Assert.Equal("Hello Proto", response.Message);
        }
    }

    [Fact]
    public async Task Unary_DefaultCodec_UsesProto()
    {
        // No codec specified — should default to proto and still work
        var (server, channel) = CreateSetup();
        using (server)
        {
            var response = await channel.UnaryAsync<HelloRequest, HelloResponse>(
                "/example.GreeterService/SayHello",
                new HelloRequest { Name = "Default" });
            Assert.Equal("Hello Default", response.Message);
        }
    }

    // --- Test service ---

    private class JsonTestGreeterService
    {
        public Task<HelloResponse> SayHello(HelloRequest request, ConnectContext context)
        {
            if (string.IsNullOrEmpty(request.Name))
                throw new ConnectException(ConnectCode.InvalidArgument, "name is required");
            return Task.FromResult(new HelloResponse { Message = $"Hello {request.Name}" });
        }
    }

    private class JsonTestGreeterServiceDefinition : IConnectServiceDefinition
    {
        public static JsonTestGreeterServiceDefinition Instance { get; } = new();
        public string ServiceName => "example.GreeterService";
        public System.Collections.Generic.IReadOnlyList<ConnectMethodDescriptor> Methods { get; } = new[]
        {
            new ConnectMethodDescriptor(
                "/example.GreeterService/SayHello",
                HelloRequest.Parser,
                async (service, req, ctx) => (IMessage)await ((JsonTestGreeterService)service)
                    .SayHello((HelloRequest)req, ctx))
        };
    }
}
