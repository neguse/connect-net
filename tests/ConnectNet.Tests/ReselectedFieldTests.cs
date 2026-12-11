using System;
using System.Linq;
using ConnectNet.Tests.Proto;
using ConnectNet.Validation;
using ConnectNet.Validation.Cel.Protobuf;
using ConnectNet.Validation.Cel.Runtime;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// A rule may select one field as often as the message has items. Converting the field takes
/// time proportional to its size, so it is converted once for each message value.
/// </summary>
public class ReselectedFieldTests
{
    private readonly ProtoValidator _validator = new();

    private static long AllocatedBy(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Theory]
    [InlineData("values")]
    [InlineData("counts")]
    [InlineData("data")]
    [InlineData("payload")]
    [InlineData("names")]
    public void FieldSelectedTwice_IsTheSameValue(string field)
    {
        var provider = new ProtoTypeProvider(new[] { ValidationTestReflection.Descriptor });
        var message = new ReselectedFieldsTestMessage
        {
            Values = { 1 },
            Counts = { { "a", 1 } },
            Data = ByteString.CopyFromUtf8("data"),
            Payload = Any.Pack(new StringTestMessage { Name = "x" }),
            Names = { "n" },
        };
        var value = (MessageValue)provider.ToCelValue(message);

        Assert.Same(value.GetField(field), value.GetField(field));
    }

    [Fact]
    public void FieldOfAnotherMessageValue_IsConvertedForIt()
    {
        var provider = new ProtoTypeProvider(new[] { ValidationTestReflection.Descriptor });
        var first = (MessageValue)provider.ToCelValue(new ReselectedFieldsTestMessage { Values = { 1 } });
        var second = (MessageValue)provider.ToCelValue(new ReselectedFieldsTestMessage { Values = { 2 } });

        Assert.Equal("[1]", first.GetField("values").ToString());
        Assert.Equal("[2]", second.GetField("values").ToString());
    }

    public static TheoryData<string> Fields => new() { "values", "counts", "data", "payload" };

    [Theory]
    [MemberData(nameof(Fields))]
    public void RuleThatSelectsAFieldForEveryItem_ConvertsItOnce(string field)
    {
        const int items = 20_000;
        var msg = new ReselectedFieldsTestMessage();
        switch (field)
        {
            case "values":
                msg.Values.AddRange(Enumerable.Repeat(1, items));
                break;
            case "counts":
                for (int i = 0; i < items; i++) msg.Counts[i.ToString("x")] = 1;
                break;
            case "data":
                msg.Data = ByteString.CopyFrom(new byte[items]);
                msg.Names.AddRange(Enumerable.Repeat("n", items));
                break;
            case "payload":
                msg.Payload = Any.Pack(new StringTestMessage { Name = new string('x', items) });
                msg.Data = ByteString.CopyFromUtf8("d");
                msg.Names.AddRange(Enumerable.Repeat("n", items));
                break;
        }
        _validator.Validate(new ReselectedFieldsTestMessage());

        ValidationResult? result = null;
        long allocated = AllocatedBy(() => result = _validator.Validate(msg));

        Assert.True(result!.IsValid);
        // Converting the field for every item allocates the size of the field times the items.
        Assert.InRange(allocated, 0, 1000L * items);
    }
}
