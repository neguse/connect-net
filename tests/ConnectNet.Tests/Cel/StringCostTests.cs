using System;
using System.Collections.Generic;
using System.Linq;
using ConnectNet.Validation.Cel;
using ConnectNet.Validation.Cel.Checker;
using ConnectNet.Validation.Cel.Protovalidate;
using ConnectNet.Validation.Cel.Runtime;
using Xunit;

namespace ConnectNet.Tests.Cel;

/// <summary>
/// The evaluation budget bounds what a function does with text from the message: a function
/// is charged for the text it reads and for a result that can outgrow it, and its work is
/// linear in the charge.
/// </summary>
public class StringCostTests
{
    private const int TextLength = 10_000;

    private static readonly string Text = new('a', TextLength);

    private static CelEnvironment NewEnv()
    {
        var env = new CelEnvironment()
            .AddStandardLibrary()
            .AddStringsExtension()
            .AddVariable("text", CelType.String)
            .AddVariable("other", CelType.String)
            .AddVariable("data", CelType.Bytes)
            .AddVariable("many", CelType.List(CelType.String));
        return ProtovalidateFunctions.AddTo(env);
    }

    private static Activation Bind(string text, string other = "", int many = 0)
    {
        var shared = StringValue.Of(text);
        return Activation.Of(new Dictionary<string, CelValue>
        {
            ["text"] = shared,
            ["other"] = StringValue.Of(other),
            ["data"] = new BytesValue(System.Text.Encoding.UTF8.GetBytes(text)),
            ["many"] = new ListValue(Enumerable.Repeat<CelValue>(shared, many).ToArray()),
            ["now"] = new TimestampValue(1_700_000_000, 0),
        });
    }

    private static CelValue Eval(string expression, Activation bindings, long budget = EvalContext.DefaultBudget) =>
        NewEnv().Compile(expression).Evaluate(bindings, budget);

    [Theory]
    [InlineData("text.contains('b')")]
    [InlineData("'b'.contains(text)")]
    [InlineData("'b'.startsWith(text)")]
    [InlineData("'b'.endsWith(text)")]
    [InlineData("data.contains(b'b')")]
    [InlineData("b'b'.startsWith(data)")]
    [InlineData("b'b'.endsWith(data)")]
    [InlineData("text.size() > 0")]
    [InlineData("text.matches('b')")]
    [InlineData("text.indexOf('b') < 0")]
    [InlineData("'b'.indexOf(text) < 0")]
    [InlineData("text.lastIndexOf('b') < 0")]
    [InlineData("'b'.lastIndexOf(text) < 0")]
    [InlineData("text.charAt(0) == 'a'")]
    [InlineData("text.lowerAscii() == ''")]
    [InlineData("text.upperAscii() == ''")]
    [InlineData("text.replace('b', 'c') == ''")]
    [InlineData("'b'.replace(text, 'c') == ''")]
    [InlineData("text.split('b').size() == 1")]
    [InlineData("'b'.split(text).size() == 1")]
    [InlineData("text.substring(1) == ''")]
    [InlineData("text.trim() == ''")]
    [InlineData("text.reverse() == ''")]
    [InlineData("strings.quote(text) == ''")]
    [InlineData("[text].join() == ''")]
    [InlineData("['a', 'a'].join(text) == ''")]
    [InlineData("'%s'.format([text]) == ''")]
    [InlineData("text.format([]) == ''")]
    [InlineData("int(text) == 0")]
    [InlineData("uint(text) == 0u")]
    [InlineData("double(text) == 0.0")]
    [InlineData("duration(text) == duration('0s')")]
    [InlineData("timestamp(text) == now")]
    [InlineData("string(data) == ''")]
    [InlineData("bytes(text) == b''")]
    [InlineData("text + 'b' == ''")]
    [InlineData("text.isEmail()")]
    [InlineData("text.isHostname()")]
    [InlineData("text.isUri()")]
    [InlineData("text.isUriRef()")]
    [InlineData("text.isIp()")]
    [InlineData("text.isIpPrefix()")]
    [InlineData("text.isHostAndPort(true)")]
    [InlineData("[text, 'b'].unique()")]
    public void FunctionThatReadsText_IsChargedForItsLength(string expression)
    {
        var bindings = Bind(Text);

        Eval(expression, bindings, budget: 2 * TextLength + 100);
        Assert.Throws<CelEvaluationException>(() => Eval(expression, bindings, budget: TextLength - 1));
    }

    [Theory]
    [InlineData("text.startsWith('b')")]
    [InlineData("text.endsWith('b')")]
    [InlineData("data.startsWith(b'b')")]
    [InlineData("data.endsWith(b'b')")]
    [InlineData("data.size() > 0")]
    public void FunctionThatReadsOnlyTheStartOrEnd_IsNotChargedForTheRest(string expression)
    {
        Eval(expression, Bind(Text), budget: 100);
    }

    [Theory]
    [InlineData("many.join() == ''")]
    [InlineData("many.join(',') == ''")]
    [InlineData("text.replace('', text) == ''")]
    [InlineData("text.replace('a', text) == ''")]
    [InlineData("'%s'.format([many]) == ''")]
    [InlineData("'%s'.format([{1: many}]) == ''")]
    [InlineData("'%x'.format([many.join()]) == ''")]
    public void ResultThatOutgrowsWhatWasRead_IsChargedAsItIsBuilt(string expression)
    {
        // Each result would be a hundred million characters.
        var bindings = Bind(Text, many: TextLength);
        var program = NewEnv().Compile(expression);
        program.Evaluate(Bind("a", many: 1));

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<CelEvaluationException>(() => program.Evaluate(bindings, budget: 20 * TextLength));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, 0, 100 * TextLength);
    }

    [Theory]
    [InlineData("'%.100000000f'.format([1.5]) == ''")]
    [InlineData("'%.100000000e'.format([1.5]) == ''")]
    public void Precision_IsChargedBeforeItsDigitsAreProduced(string expression)
    {
        var program = NewEnv().Compile(expression);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<CelEvaluationException>(() => program.Evaluate(Bind("")));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, 0, 1_000_000);
    }

    [Fact]
    public void RepeatingACallInAComprehension_IsBoundedByTheBudget()
    {
        // Each iteration reads the same text again; nothing of the message is used up by it.
        var bindings = Bind(Text, many: TextLength);

        foreach (var call in new[] { "text.lowerAscii() == x", "!text.contains('b')", "text.size() > 0", "text.charAt(0) == 'a'", "text.isUriRef()" })
        {
            Assert.Equal(BoolValue.True, Eval("many.all(x, " + call + ")", Bind(Text, many: 3)));
            Assert.Throws<CelEvaluationException>(() => Eval("many.all(x, " + call + ")", bindings));
        }
    }

    [Theory]
    [InlineData("contains")]
    [InlineData("indexOf")]
    [InlineData("lastIndexOf")]
    [InlineData("replace")]
    [InlineData("split")]
    [InlineData("bytes contains")]
    public void Search_TakesLinearTime_OnTextBuiltAgainstIt(string function)
    {
        // A search that restarts after each failed candidate compares about half a million
        // characters at each of a million positions here.
        const int half = 250_000;
        var unit = string.Concat(Enumerable.Repeat("ab", half));
        var bindings = Bind(string.Concat(Enumerable.Repeat("ab", 4 * half)), other: unit + "cb" + unit);
        string expression = function switch
        {
            "contains" => "!text.contains(other)",
            "indexOf" => "text.indexOf(other) == -1",
            "lastIndexOf" => "text.lastIndexOf(other) == -1",
            "replace" => "text.replace(other, '') == text",
            "split" => "text.split(other).size() == 1",
            _ => "!data.contains(bytes(other))",
        };

        Assert.Equal(BoolValue.True, Eval(expression, bindings, budget: 100_000_000));
    }

    [Fact]
    public void Duration_IsParsedInLinearTime()
    {
        // Two hundred thousand terms; a parser that copies the rest after each term copies
        // forty billion characters.
        var bindings = Bind(string.Concat(Enumerable.Repeat("0s", 200_000)) + "1h");

        Assert.Equal(BoolValue.True, Eval("duration(text) == duration('1h')", bindings));
    }

    [Fact]
    public void LastIndexOf_AgreesWithScanningBackwards()
    {
        var random = new Random(1);
        var program = NewEnv().Compile("[text.lastIndexOf(other), text.lastIndexOf(other, int(many[0]))]");
        for (int round = 0; round < 5_000; round++)
        {
            var text = Letters(random, random.Next(12));
            var sought = Letters(random, 1 + random.Next(3));
            int offset = random.Next(text.Length + 1);
            var result = program.Evaluate(Activation.Of(new Dictionary<string, CelValue>
            {
                ["text"] = StringValue.Of(text),
                ["other"] = StringValue.Of(sought),
                ["many"] = new ListValue(new CelValue[] { StringValue.Of(offset.ToString()) }),
            }));

            var expected = offset >= CodePointCount(text) && offset > 0 || text.Length == 0 && offset == 0
                ? null
                : $"[{LastIndex(text, sought, int.MaxValue)}, {LastIndex(text, sought, offset)}]";
            if (expected != null)
                Assert.Equal(expected, result.ToString());
        }
    }

    // Code point index of the last occurrence that starts at or before the code point offset.
    private static int LastIndex(string text, string sought, int offset)
    {
        var runes = text.EnumerateRunes().ToArray();
        var soughtRunes = sought.EnumerateRunes().ToArray();
        for (int i = Math.Min(offset, runes.Length - soughtRunes.Length); i >= 0; i--)
        {
            if (runes.Skip(i).Take(soughtRunes.Length).SequenceEqual(soughtRunes))
                return i;
        }
        return -1;
    }

    private static int CodePointCount(string text) => text.EnumerateRunes().Count();

    private static string Letters(Random random, int length)
    {
        string[] letters = { "a", "b", "\U0001F600" };
        return string.Concat(Enumerable.Range(0, length).Select(_ => letters[random.Next(letters.Length)]));
    }
}
