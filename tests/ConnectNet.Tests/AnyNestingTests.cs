using System;
using System.Text;
using ConnectNet.Tests.Proto;
using ConnectNet.Validation;
using ConnectNet.Validation.Cel.Protobuf;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// A <c>google.protobuf.Any</c> packed in an <c>Any</c> nests as deep as the message is long,
/// out of reach of the parser's recursion limit. Whichever rule reads the value, validation
/// follows a bounded number of nested messages and fails the evaluation past that.
/// </summary>
public class AnyNestingTests
{
    private const string TypePrefix = "type.googleapis.com/";

    /// <summary>Layers in a message of a couple of megabytes, well inside the default receive limit.</summary>
    private const int ManyLayers = 50_000;

    private readonly ProtoValidator _validator = new();

    /// <summary>
    /// <paramref name="layers"/> layers of <c>Any</c>, the innermost packing a message of type
    /// <paramref name="typeName"/> with the bytes <paramref name="packed"/>. Written straight
    /// to the wire, since packing layer by layer copies every layer again.
    /// </summary>
    private static Any Wrap(string typeName, byte[] packed, int layers)
    {
        var innerUrl = Encoding.ASCII.GetBytes(TypePrefix + typeName);
        var outerUrl = Encoding.ASCII.GetBytes(TypePrefix + Any.Descriptor.FullName);

        // A length-delimited field with a one-byte tag.
        static int Field(int length) => 1 + CodedOutputStream.ComputeLengthSize(length) + length;

        // sizes[k] is the encoded size of the Any with k layers below it.
        var sizes = new int[layers];
        sizes[0] = Field(innerUrl.Length) + Field(packed.Length);
        for (int k = 1; k < layers; k++)
            sizes[k] = Field(outerUrl.Length) + Field(sizes[k - 1]);

        var buffer = new byte[sizes[layers - 1]];
        var output = new CodedOutputStream(buffer);
        for (int k = layers - 1; k >= 0; k--)
        {
            output.WriteTag(Any.TypeUrlFieldNumber, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(k == 0 ? innerUrl : outerUrl));
            output.WriteTag(Any.ValueFieldNumber, WireFormat.WireType.LengthDelimited);
            output.WriteLength(k == 0 ? packed.Length : sizes[k - 1]);
        }
        packed.CopyTo(buffer, (int)output.Position);
        return Any.Parser.ParseFrom(buffer);
    }

    private static Any Wrap(IMessage message, int layers) =>
        Wrap(message.Descriptor.FullName, message.ToByteArray(), layers);

    /// <summary>The bytes <paramref name="action"/> allocates on this thread.</summary>
    private static long AllocatedBy(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>A message with <paramref name="any"/> in a field whose rule counts the elements.</summary>
    private static AnyTestMessage Counted(string field, Any any)
    {
        var msg = new AnyTestMessage();
        switch (field)
        {
            case "details": msg.Details.Add(any); break;
            case "by_name": msg.ByName.Add("k", any); break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
        return msg;
    }

    /// <summary>A message with <paramref name="any"/> in a field whose rule reads what it packs.</summary>
    private static IMessage Read(string field, Any any)
    {
        switch (field)
        {
            case "details": return new AnyElementsTestMessage { Details = { any } };
            case "by_name": return new AnyElementsTestMessage { ByName = { { "k", any } } };
            case "payload": return new AnyTestMessage { Payload = any };
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(ProtoValues.MaxNestingDepth)]
    public void AnyWithinTheLimit_IsUnpacked(int layers)
    {
        var named = new AnyTestMessage { Payload = Wrap(new StringTestMessage { Name = "Alice" }, layers) };
        var unnamed = new AnyTestMessage { Payload = Wrap(new StringTestMessage(), layers) };

        Assert.True(_validator.Validate(named).IsValid);
        var violation = Assert.Single(_validator.Validate(unnamed).Violations);
        Assert.Equal("payload.name", violation.ConstraintId);
    }

    [Theory]
    [InlineData("details")]
    [InlineData("by_name")]
    [InlineData("payload")]
    public void AnyBeyondTheLimit_FailsTheRuleThatReadsIt(string field)
    {
        var msg = Read(field, Wrap(new StringTestMessage { Name = "Alice" }, ProtoValues.MaxNestingDepth + 1));

        var ex = Assert.Throws<ValidationEvaluationException>(() => _validator.Validate(msg));
        Assert.Contains("nesting exceeds limit", ex.Message);
    }

    [Theory]
    [InlineData("details")]
    [InlineData("by_name")]
    [InlineData("payload")]
    public void DeeplyNestedAny_CostsABoundedNumberOfLayers_WhenRead(string field)
    {
        var msg = Read(field, Wrap(new StringTestMessage { Name = "Alice" }, ManyLayers));
        _validator.Validate((IMessage)Activator.CreateInstance(msg.GetType())!); // compile the plan outside the measurement

        long allocated = AllocatedBy(() => Assert.Throws<ValidationEvaluationException>(() => _validator.Validate(msg)));

        Assert.InRange(allocated, 0, 2L * ProtoValues.MaxNestingDepth * msg.CalculateSize());
    }

    // A rule on a repeated or map field has every element converted before it runs, so a rule
    // that only counts them meets the limit as well.
    [Theory]
    [InlineData("details")]
    [InlineData("by_name")]
    public void AnyBeyondTheLimit_FailsTheRuleThatCountsIt(string field)
    {
        var msg = Counted(field, Wrap(new StringTestMessage { Name = "Alice" }, ProtoValues.MaxNestingDepth + 1));

        var ex = Assert.Throws<ValidationEvaluationException>(() => _validator.Validate(msg));
        Assert.Contains("nesting exceeds limit", ex.Message);
    }

    [Theory]
    [InlineData("details")]
    [InlineData("by_name")]
    public void DeeplyNestedAny_CostsABoundedNumberOfLayers_WhenCounted(string field)
    {
        var msg = Counted(field, Wrap(new StringTestMessage { Name = "Alice" }, ManyLayers));
        _validator.Validate(new AnyTestMessage()); // compile the plan outside the measurement

        long allocated = AllocatedBy(() => Assert.Throws<ValidationEvaluationException>(() => _validator.Validate(msg)));

        Assert.InRange(allocated, 0, 2L * ProtoValues.MaxNestingDepth * msg.CalculateSize());
    }

    // Two encodings of the same StringTestMessage: name then code, and code then name.
    private static readonly byte[] NameThenCode = { 0x0A, 0x01, (byte)'n', 0x1A, 0x01, (byte)'c' };
    private static readonly byte[] CodeThenName = { 0x1A, 0x01, (byte)'c', 0x0A, 0x01, (byte)'n' };
    private static readonly byte[] AnotherName = { 0x0A, 0x01, (byte)'m', 0x1A, 0x01, (byte)'c' };

    private static AnyEqualityTestMessage Pair(byte[] a, byte[] b, int layers)
    {
        var typeName = StringTestMessage.Descriptor.FullName;
        return new AnyEqualityTestMessage
        {
            A = new AnyNodeTestMessage { Payload = Wrap(typeName, a, layers) },
            B = new AnyNodeTestMessage { Payload = Wrap(typeName, b, layers) },
        };
    }

    // In a pair, the packed message is nested one deeper than it has layers: the node holds the outermost Any.
    [Theory]
    [InlineData(1)]
    [InlineData(ProtoValues.MaxNestingDepth - 1)]
    public void EqualityWithinTheLimit_ComparesWhatIsPacked(int layers)
    {
        Assert.True(_validator.Validate(Pair(NameThenCode, CodeThenName, layers)).IsValid);
        Assert.False(_validator.Validate(Pair(NameThenCode, AnotherName, layers)).IsValid);
    }

    [Fact]
    public void EqualityBeyondTheLimit_IsAnEvaluationError()
    {
        var msg = Pair(NameThenCode, CodeThenName, ProtoValues.MaxNestingDepth);

        var ex = Assert.Throws<ValidationEvaluationException>(() => _validator.Validate(msg));
        Assert.Contains("nesting exceeds limit", ex.Message);
    }

    [Fact]
    public void EqualityOfDeeplyNestedAny_CostsABoundedNumberOfLayers()
    {
        var msg = Pair(NameThenCode, AnotherName, ManyLayers);
        _validator.Validate(new AnyEqualityTestMessage()); // compile the plan outside the measurement

        long allocated = AllocatedBy(() => Assert.Throws<ValidationEvaluationException>(() => _validator.Validate(msg)));

        Assert.InRange(allocated, 0, 2L * ProtoValues.MaxNestingDepth * msg.CalculateSize());
    }

    /// <summary>A chain of <paramref name="nodes"/> nested nodes, the last one holding <paramref name="payload"/>.</summary>
    private static AnyNodeTestMessage Chain(int nodes, Any payload)
    {
        var last = new AnyNodeTestMessage { Payload = payload };
        for (int i = 1; i < nodes; i++)
            last = new AnyNodeTestMessage { Child = last };
        return last;
    }

    /// <summary><paramref name="rounds"/> times over: a chain of <paramref name="nodes"/> nodes, packed in an Any.</summary>
    private static AnyNodeTestMessage ChainsInAny(byte[] innermost, int nodes, int rounds)
    {
        var chain = Chain(nodes, Wrap(StringTestMessage.Descriptor.FullName, innermost, layers: 1));
        for (int i = 1; i < rounds; i++)
            chain = Chain(nodes, Any.Pack(chain));
        return chain;
    }

    [Fact]
    public void Equality_CountsNestedMessagesAndAnyLayersTogether()
    {
        // Neither the chains nor the Any layers alone come near the limit.
        const int nodes = 5;
        static AnyEqualityTestMessage Chains(byte[] a, byte[] b, int rounds) =>
            new() { A = ChainsInAny(a, nodes, rounds), B = ChainsInAny(b, nodes, rounds) };

        Assert.True(_validator.Validate(Chains(NameThenCode, CodeThenName, rounds: 3)).IsValid);
        Assert.False(_validator.Validate(Chains(NameThenCode, AnotherName, rounds: 3)).IsValid);
        var ex = Assert.Throws<ValidationEvaluationException>(() => _validator.Validate(Chains(NameThenCode, CodeThenName, rounds: 8)));
        Assert.Contains("nesting exceeds limit", ex.Message);
    }
}
