using System;
using ConnectNet.Validation.Cel.Runtime;
using Xunit;

namespace ConnectNet.Tests.Cel;

public class LinearSearchTests
{
    private static int Find(string text, string sought, int start = 0) =>
        new LinearSearch<char>(sought.AsMemory()).IndexIn(text, start);

    [Theory]
    [InlineData("tacocat", "c", 0, 2)]
    [InlineData("tacocat", "c", 3, 4)]
    [InlineData("tacocat", "c", 5, -1)]
    [InlineData("tacocat", "cat", 0, 4)]
    [InlineData("tacocat", "tacocat", 0, 0)]
    [InlineData("tacocat", "tacocats", 0, -1)]
    [InlineData("aaab", "aab", 0, 1)]
    [InlineData("abababc", "ababc", 0, 2)]
    [InlineData("", "a", 0, -1)]
    [InlineData("abc", "", 0, 0)]
    [InlineData("abc", "", 3, 3)]
    public void FindsTheFirstOccurrenceFromTheStart(string text, string sought, int start, int expected)
    {
        Assert.Equal(expected, Find(text, sought, start));
    }

    [Fact]
    public void AgreesWithTheFrameworkSearch()
    {
        // Two letters make repeats, and so partial matches that have to fall back, frequent.
        var random = new Random(1);
        for (int round = 0; round < 20_000; round++)
        {
            var text = Letters(random, random.Next(40));
            var sought = Letters(random, 1 + random.Next(6));
            int start = random.Next(text.Length + 1);

            Assert.Equal(text.IndexOf(sought, start, StringComparison.Ordinal), Find(text, sought, start));
        }
    }

    [Fact]
    public void OneSearchObjectFindsEveryOccurrence()
    {
        var search = new LinearSearch<char>("aa".AsMemory());

        Assert.Equal(0, search.IndexIn("aaaa", 0));
        Assert.Equal(1, search.IndexIn("aaaa", 1));
        Assert.Equal(2, search.IndexIn("aaaa", 2));
        Assert.Equal(-1, search.IndexIn("aaaa", 3));
    }

    [Fact]
    public void SearchesOtherElementTypes()
    {
        Assert.Equal(2, new LinearSearch<byte>(new byte[] { 3, 4 }).IndexIn(new byte[] { 1, 2, 3, 4 }, 0));
        Assert.Equal(1, new LinearSearch<int>(new[] { 0x1F600 }).IndexIn(new[] { 'a', 0x1F600 }, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TextBuiltAgainstTheSearch_TakesLinearTime(bool periodic)
    {
        // Either text makes a search that restarts after each failed candidate compare about
        // half a million elements at each of a million positions.
        const int half = 250_000;
        string text, sought;
        if (periodic)
        {
            var unit = string.Concat(System.Linq.Enumerable.Repeat("ab", half));
            text = string.Concat(System.Linq.Enumerable.Repeat("ab", 4 * half));
            sought = unit + "cb" + unit;
        }
        else
        {
            text = new string('a', 8 * half);
            sought = new string('a', 2 * half) + "b";
        }

        Assert.Equal(-1, Find(text, sought));
    }

    private static string Letters(Random random, int length)
    {
        var chars = new char[length];
        for (int i = 0; i < length; i++) chars[i] = random.Next(2) == 0 ? 'a' : 'b';
        return new string(chars);
    }
}
