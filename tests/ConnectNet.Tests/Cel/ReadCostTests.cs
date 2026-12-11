using System.Collections.Generic;
using System.Linq;
using ConnectNet.Tests.Proto;
using ConnectNet.Validation.Cel;
using ConnectNet.Validation.Cel.Checker;
using ConnectNet.Validation.Cel.Protobuf;
using ConnectNet.Validation.Cel.Runtime;
using Google.Protobuf;
using Xunit;

namespace ConnectNet.Tests.Cel;

/// <summary>
/// Comparing a value, looking it up and copying it into a message all read it, and an
/// expression inside a comprehension may do any of them once for every item. The budget is
/// charged for what is read, so repeating the expression cannot outrun it.
/// </summary>
public class ReadCostTests
{
    private const int Size = 10_000;
    private const long Allowance = 100_000_000;

    private static readonly ProtoTypeProvider Provider = new(new[] { ValidationTestReflection.Descriptor });

    private static string Text(char last) => new string('a', Size - 1) + last;

    private static byte[] Data(byte first)
    {
        var data = new byte[Size];
        data[0] = first;
        return data;
    }

    private static ListValue Ints(int first) =>
        new(Enumerable.Range(0, Size).Select(i => (CelValue)IntValue.Of(i == 0 ? first : 1)).ToArray());

    private static CelValue ByName(string name) =>
        MapValue.Create(new[] { new KeyValuePair<CelValue, CelValue>(StringValue.Of(name), IntValue.Of(1)) });

    private static CelValue Message(int firstValue)
    {
        var message = new ReselectedFieldsTestMessage { Data = ByteString.CopyFrom(Data(0)) };
        message.Values.AddRange(Enumerable.Range(0, Size).Select(i => i == 0 ? firstValue : 1));
        return Provider.ToCelValue(message);
    }

    // Each value is its own instance: none of these comparisons can be answered by identity.
    private static Activation Bindings() => Activation.Of(new Dictionary<string, CelValue>
    {
        ["text"] = StringValue.Of(Text('a')),
        ["same"] = StringValue.Of(Text('a')),
        ["ending"] = StringValue.Of(Text('z')),
        ["starting"] = StringValue.Of("z" + Text('a').Substring(1)),
        ["longer"] = StringValue.Of(Text('a') + "a"),
        ["data"] = new BytesValue(Data(0)),
        ["sameData"] = new BytesValue(Data(0)),
        ["otherData"] = new BytesValue(Data(1)),
        ["ints"] = Ints(1),
        ["sameInts"] = Ints(1),
        ["otherInts"] = Ints(2),
        ["byName"] = ByName(Text('a')),
        ["sameByName"] = ByName(Text('a')),
        ["texts"] = new ListValue(Enumerable.Range(0, 10).Select(i => (CelValue)StringValue.Of(Text((char)('0' + i)))).ToArray()),
        ["message"] = Message(1),
        ["sameMessage"] = Message(1),
        ["otherMessage"] = Message(2),
        ["items"] = new ListValue(Enumerable.Repeat((CelValue)IntValue.Of(1), 2_000).ToArray()),
        ["few"] = new ListValue(Enumerable.Repeat((CelValue)IntValue.Of(1), 20).ToArray()),
    });

    private static CelProgram Plan(string expression)
    {
        var env = new CelEnvironment(new Container("validation_test"), Provider, Provider).AddStandardLibrary();
        var parsed = env.Parse(expression);
        Assert.True(parsed.IsSuccess, parsed.Errors.FormatAll());
        return env.PlanUnchecked(parsed);
    }

    private static long Spent(string expression, out CelValue result)
    {
        var budget = new EvalBudget(Allowance);
        result = Plan(expression).Evaluate(Bindings(), budget);
        return Allowance - budget.Remaining;
    }

    [Theory]
    // Text and bytes that are the same from start to end.
    [InlineData("text == same", Size)]
    [InlineData("text != same", Size)]
    [InlineData("data == sameData", Size)]
    [InlineData("text <= same", Size)]
    [InlineData("text > same", Size)]
    [InlineData("data >= sameData", Size)]
    // The same until the last character.
    [InlineData("text == ending", Size - 1)]
    [InlineData("text < ending", Size - 1)]
    [InlineData("ending in texts", 10 * (Size - 1))]
    // A key is read to be looked up or entered, present or not.
    [InlineData("text in byName", Size)]
    [InlineData("ending in byName", Size)]
    [InlineData("byName[text]", Size)]
    [InlineData("{text: 1}", Size)]
    // Aggregates, item by item.
    [InlineData("ints == sameInts", Size)]
    [InlineData("byName == sameByName", Size)]
    [InlineData("message == sameMessage", 2 * Size)]
    // A message copies what it is made from.
    [InlineData("ReselectedFieldsTestMessage{values: ints}", Size)]
    [InlineData("ReselectedFieldsTestMessage{data: data}", Size)]
    [InlineData("ReselectedFieldsTestMessage{counts: {text: 1}}", 2 * Size)]
    [InlineData("ReselectedFieldsTestMessage{payload: message}", 2 * Size)]
    [InlineData("ReselectedFieldsTestMessage{payload: ints}", 2 * Size)]
    [InlineData("ReselectedFieldsTestMessage{payload: byName}", 2 * Size)]
    [InlineData("ReselectedFieldsTestMessage{payload: data}", 2 * Size)]
    public void Reading_IsCharged(string expression, long atLeast)
    {
        long spent = Spent(expression, out var result);

        Assert.False(result.IsError, result.ToString());
        Assert.True(spent >= atLeast, $"{expression} was charged {spent}");
    }

    [Theory]
    [InlineData("text == starting")]
    [InlineData("text == longer")]
    [InlineData("text < starting")]
    [InlineData("data == otherData")]
    [InlineData("data < otherData")]
    [InlineData("ints == otherInts")]
    [InlineData("ints == [1]")]
    [InlineData("message == otherMessage")]
    public void ReadingThatStopsAtTheStart_IsChargedForNoMore(string expression)
    {
        long spent = Spent(expression, out var result);

        Assert.False(result.IsError, result.ToString());
        Assert.True(spent < 100, $"{expression} was charged {spent}");
    }

    [Theory]
    [InlineData("byName[ints]", "no such key of type 'list'")]
    [InlineData("byName[data]", "no such key of type 'bytes'")]
    [InlineData("byName[message]", "no such key of type 'validation_test.ReselectedFieldsTestMessage'")]
    [InlineData("byName['a']", "no such key: \"a\"")]
    [InlineData("byName[1]", "no such key: 1")]
    public void MissingKey_IsShownOnlyWhenItWasLookedUp(string expression, string message)
    {
        Spent(expression, out var result);

        Assert.Equal(message, Assert.IsType<ErrorValue>(result).Message);
    }

    [Theory]
    [InlineData("text in byName")]
    [InlineData("byName[text] == 1")]
    [InlineData("text == same")]
    [InlineData("text <= same")]
    [InlineData("data == sameData")]
    [InlineData("ints == sameInts")]
    [InlineData("message == sameMessage")]
    [InlineData("{text: 1}.size() == 1")]
    [InlineData("ReselectedFieldsTestMessage{payload: message} != null")]
    public void ReadingForEveryItem_RunsOutOfBudget(string expression)
    {
        Assert.Equal("true", Plan($"few.all(i, {expression})").Evaluate(Bindings()).ToString());

        var ex = Assert.Throws<CelEvaluationException>(() => Plan($"items.all(i, {expression})").Evaluate(Bindings()));
        Assert.Contains("budget", ex.Message);
    }
}
