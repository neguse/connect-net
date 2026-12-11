using ConnectNet.Tests.Proto;
using ConnectNet.Validation;
using Google.Protobuf.WellKnownTypes;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// An <c>Any</c> in a repeated or map field may have no CEL value, because the schema does not
/// know its type. The elements are converted when a rule reads them, so that concerns only a
/// rule that does.
/// </summary>
public class AnyElementTests
{
    private readonly ProtoValidator _validator = new();

    private static Any Known(string name) => Any.Pack(new StringTestMessage { Name = name });

    private static Any Unknown() => new() { TypeUrl = "type.googleapis.com/no.such.Message" };

    [Fact]
    public void CountRules_DoNotReadTheElements()
    {
        var msg = new AnyTestMessage();
        msg.Details.Add(Unknown());
        msg.ByName.Add("k", Unknown());

        Assert.True(_validator.Validate(msg).IsValid);
    }

    [Fact]
    public void CountRules_CountElementsOfUnknownType()
    {
        var msg = new AnyTestMessage();
        for (int i = 0; i < 5; i++)
        {
            msg.Details.Add(Unknown());
            msg.ByName.Add("k" + i, Unknown());
        }

        var result = _validator.Validate(msg);

        Assert.Contains(result.Violations, v => v.FieldPath == "details" && v.ConstraintId == "repeated.max_items");
        Assert.Contains(result.Violations, v => v.FieldPath == "by_name" && v.ConstraintId == "map.max_pairs");
    }

    [Fact]
    public void RuleThatReadsTheElements_SeesWhatIsPacked()
    {
        var named = new AnyElementsTestMessage();
        named.Details.Add(Known("Alice"));
        named.ByName.Add("k", Known("Bob"));
        var unnamed = new AnyElementsTestMessage();
        unnamed.Details.Add(Known(""));
        unnamed.ByName.Add("k", Known(""));

        Assert.True(_validator.Validate(named).IsValid);
        var result = _validator.Validate(unnamed);
        Assert.Contains(result.Violations, v => v.ConstraintId == "details.named");
        Assert.Contains(result.Violations, v => v.ConstraintId == "by_name.named");
    }

    [Theory]
    [InlineData("details")]
    [InlineData("by_name")]
    public void RuleThatReadsAnElementOfUnknownType_IsAnEvaluationError(string field)
    {
        var msg = new AnyElementsTestMessage();
        if (field == "details")
        {
            msg.Details.Add(Known("Alice"));
            msg.Details.Add(Unknown());
        }
        else
        {
            msg.ByName.Add("a", Known("Alice"));
            msg.ByName.Add("b", Unknown());
        }

        var ex = Assert.Throws<ValidationEvaluationException>(() => _validator.Validate(msg));
        Assert.Contains("unknown type", ex.Message);
    }
}
