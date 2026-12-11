using System;
using System.Linq;
using System.Threading;
using ConnectNet.Validation.Internal;
using ConnectNet.Validation.Internal.Re2;
using Xunit;

namespace ConnectNet.Tests;

/// <summary>
/// buf.validate defines string.pattern / bytes.pattern as RE2, so what a schema accepts here
/// must be what protovalidate-go accepts for the same .proto. These pin the places where the
/// regular expressions of .NET read a pattern differently, and what bounds a match. The
/// answers stated here are the ones of Go's regexp package.
/// </summary>
[Collection(Cache)]
public class Re2PatternTests
{
    /// <summary>
    /// The tests that fill the cache of compiled patterns and the ones that count on a
    /// pattern staying in it do not run at the same time.
    /// </summary>
    public const string Cache = "the cache of compiled patterns";

    private static Re2Program Program(string pattern)
    {
        var compiled = Re2Pattern.Get(pattern, out _);
        Assert.True(compiled.Program != null, pattern + ": " + compiled.Error);
        return compiled.Program!;
    }

    private static bool Matches(string pattern, string value) => Program(pattern).IsMatch(value);

    private static void AssertRejected(string pattern)
    {
        var compiled = Re2Pattern.Get(pattern, out _);
        Assert.True(compiled.Program == null, pattern + " compiles");
        Assert.False(string.IsNullOrEmpty(compiled.Error));
    }

    // --- `$` is end of input, not "end of input or just before a trailing newline" ---

    [Fact]
    public void DollarAnchor_RejectsTrailingNewline()
    {
        Assert.True(Matches("^[a-z]+$", "abc"));
        Assert.False(Matches("^[a-z]+$", "abc\n"));
    }

    [Fact]
    public void CaretAnchor_RejectsLeadingLine()
    {
        Assert.False(Matches("^[a-z]+$", "\nabc"));
    }

    [Fact]
    public void EscapedAnchors_StayLiteral()
    {
        Assert.True(Matches(@"^a\$$", "a$"));
        Assert.True(Matches(@"^\^a$", "^a"));
    }

    [Fact]
    public void AnchorsInsideCharacterClass_StayLiteral()
    {
        Assert.True(Matches("^[$^]+$", "$^"));
    }

    [Fact]
    public void MultilineFlag_KeepsLineAnchors()
    {
        // RE2 spells the flag the same way, and under it `^`/`$` really are line anchors.
        Assert.True(Matches("(?m)^b$", "a\nb"));
        Assert.True(Matches("(?m:^b$)", "a\nb"));
    }

    // --- shorthand classes are ASCII, as RE2 defines them ---

    [Fact]
    public void Digit_IsAsciiOnly()
    {
        Assert.True(Matches(@"^\d+$", "123"));
        Assert.False(Matches(@"^\d+$", "\u0661\u0662\u0663")); // Arabic-Indic digits
    }

    [Fact]
    public void Word_IsAsciiOnly()
    {
        Assert.True(Matches(@"^\w+$", "admin_1"));
        Assert.False(Matches(@"^\w+$", "\uFF41dmin")); // fullwidth 'a'
    }

    [Fact]
    public void Space_ExcludesVerticalTab()
    {
        Assert.True(Matches(@"^a\sb$", "a b"));
        Assert.True(Matches(@"^a\sb$", "a\tb"));
        Assert.False(Matches(@"^a\sb$", "a\vb"));
        Assert.False(Matches(@"^a\sb$", "a\u00A0b")); // no-break space
    }

    [Fact]
    public void NegatedShorthands_AreAsciiOnly()
    {
        Assert.True(Matches(@"^\D+$", "\u0661\u0662\u0663"));   // not ASCII digits, so \D matches
        Assert.True(Matches(@"^\W+$", "\uFF41")); // not an ASCII word character
        Assert.True(Matches(@"^\S+$", "\v"));     // not RE2 whitespace
    }

    [Fact]
    public void ShorthandInsideCharacterClass_IsAsciiOnly()
    {
        Assert.True(Matches(@"^[\d.]+$", "1.2"));
        Assert.False(Matches(@"^[\d.]+$", "\u0661.2"));
    }

    [Fact]
    public void NegatedShorthandInsideCharacterClass_IsItsAsciiComplement()
    {
        Assert.True(Matches(@"^[\D.]+$", "a.b"));
        Assert.False(Matches(@"^[\D.]+$", "1"));
        Assert.False(Matches(@"^[\D.]+$", "a1"));
    }

    // --- POSIX classes exist in RE2 and mean nothing to .NET ---

    [Fact]
    public void PosixClass_IsItsAsciiSet()
    {
        Assert.True(Matches("^[[:alnum:]]+$", "abc123"));
        Assert.False(Matches("^[[:alnum:]]+$", "ab-c"));
        Assert.True(Matches("^[[:xdigit:]]+$", "dead99"));
        Assert.True(Matches("^[[:punct:][:space:]]+$", "!? \t"));
    }

    [Fact]
    public void PosixClass_MixesWithOtherMembers()
    {
        Assert.True(Matches("^[[:digit:]abc]+$", "1a2b"));
        Assert.False(Matches("^[[:digit:]abc]+$", "1a2d"));
    }

    [Fact]
    public void NegatedPosixClass_IsItsAsciiComplement()
    {
        Assert.True(Matches("^[[:^alpha:]]+$", "123"));
        Assert.False(Matches("^[[:^alpha:]]+$", "a1"));
    }

    // --- \b is the ASCII word boundary ---

    [Fact]
    public void WordBoundary_IsAsciiOnly()
    {
        Assert.True(Matches(@"\bfoo\b", "say foo now"));
        Assert.False(Matches(@"\bfoo\b", "barfoo"));
        Assert.True(Matches(@"\bfoo\b", "\uFF41foo")); // fullwidth 'a' is not an ASCII word char
    }

    [Fact]
    public void NonWordBoundary_IsAsciiOnly()
    {
        Assert.True(Matches(@"bar\Bfoo", "barfoo"));
        Assert.False(Matches(@"bar\Bfoo", "bar foo"));
    }

    // --- ordinary patterns keep working ---

    [Fact]
    public void PlainPattern_StillMatches()
    {
        Assert.True(Matches(@"^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}$", "a.b@example.com"));
        Assert.True(Matches("colou?r", "color"));
        Assert.True(Matches("(foo|bar)+", "foobar"));
    }

    [Fact]
    public void InvalidPattern_HasNoProgram()
    {
        var compiled = Re2Pattern.Get("(", out _);

        Assert.Null(compiled.Program);
        Assert.Equal("missing closing )", compiled.Error);
    }

    [Fact]
    public void SamePattern_IsCompiledOnce()
    {
        var first = Re2Pattern.Get("^[a-z]+-compiled-once$", out var firstCost);
        var second = Re2Pattern.Get("^[a-z]+-compiled-once$", out var secondCost);

        Assert.Same(first, second);
        Assert.True(firstCost > 0);
        Assert.Equal(0, secondCost);
    }

    // --- a match takes work in proportion to the input, whatever the pattern ---

    [Theory]
    [InlineData("^([a-z0-9]+[-.]?)+$")]
    [InlineData("^(a|aa)+$")]
    [InlineData(@"^(\w+\s?)*$")]
    [InlineData("(?i)^(.*a){12}$")]
    [InlineData(@"^(\b\w+\b ?)*$")]
    [InlineData(@"^(?:\Ba+\B|a)*?$")]
    public void PatternThatBacktracks_IsMatchedInLinearTime(string pattern)
    {
        // Each of these takes a backtracking engine time that doubles with every character.
        var value = new string('a', 20_000) + "!";
        var program = Program(pattern);

        Assert.False(program.IsMatch(value, long.MaxValue, out var steps));
        Assert.InRange(steps, 1, (long)(value.Length + 1) * program.Size);
    }

    [Fact]
    public void Match_StopsOnceItHasDoneMoreThanItMay()
    {
        var program = Program("(?:a|ab|abc|b|bc|c){0,60}x");
        var value = string.Concat(Enumerable.Repeat("abc", 10_000));

        program.IsMatch(value, 5000, out var steps);

        Assert.InRange(steps, 5001, 5000 + program.Size);
    }

    [Fact]
    public void PatternThatBeginsAtTheStartOfTheText_StopsWhereItCannotGoOn()
    {
        var program = Program("^[a-z]+$");

        Assert.False(program.IsMatch("!" + new string('a', 1_000_000), long.MaxValue, out var steps));
        Assert.InRange(steps, 1, 10);
    }

    [Theory]
    // Two z are asked for and one is there.
    [InlineData(@"^\b.*(?:(?:x|)*?z){2}$", "az", false)]
    [InlineData(@"^\b.*(?:(?:x|)*?z){2}$", "azz", true)]
    // Everything after the boundary may match nothing.
    [InlineData(@"\b((?:-?)+?x??)?", "0", true)]
    [InlineData(@"\b{2}A{0,2}?((?s:\A{2,}-?)+?(?s:[[:alpha:]]{0,2}?){0,2}?)?", "0", true)]
    // Patterns that the regular expressions of .NET have answered otherwise, or not at all.
    [InlineData("(?:|a?|b)+?c", "a", false)]
    [InlineData("(?:(?:c|)+?b){2}a", "bba", true)]
    [InlineData("z(?:|(?:0A)+?)+?", "z0_", true)]
    [InlineData("^(?:|a+?)+?$", "", true)]
    [InlineData("^(?:|a+?){2}?$", "", true)]
    [InlineData("^(?:|a+?)+?$", "b", false)]
    [InlineData(@"^(\+([0-9]{1,6})|([0-9]{1,6}))?(\-)?(\d){1,4}?(\-)?(\d){7,8}(\-)?(\d){1,4}?$\b", "-98357004423319495", false)]
    [InlineData(@"^(\+([0-9]{1,6})|([0-9]{1,6}))?(\-)?(\d){1,4}?(\-)?(\d){7,8}(\-)?(\d){1,4}?$\b", "-9835700442331949", true)]
    public void LazyLoop_IsAnsweredAsRe2Answers(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, Matches(pattern, value));
    }

    [Theory]
    [InlineData("(?U)^a+$", "aaa")]
    [InlineData("(?U)^a+?$", "aaa")]
    [InlineData("^a{2,3}?$", "aaa")]
    public void LazyAndGreedy_MatchTheSameText(string pattern, string value)
    {
        Assert.True(Matches(pattern, value));
    }

    // --- the `m` flag is tracked by scope, not detected by a pattern-wide text scan ---

    [Fact]
    public void ScopedMultilineGroup_DoesNotLeakPastItsGroup()
    {
        Assert.False(Matches("(?m:a)b$", "ab\n"));
        Assert.True(Matches("(?m:a)b$", "ab"));
    }

    [Fact]
    public void ClearedMultilineFlag_KeepsEndOfTextAnchor()
    {
        Assert.False(Matches("(?i-m)^a$", "a\n"));
        Assert.True(Matches("(?i-m)^a$", "A"));
    }

    [Fact]
    public void FlagGroupAfterTheAnchor_DoesNotAffectIt()
    {
        Assert.False(Matches("^a$(?m)", "a\n"));
        Assert.True(Matches("^a$(?m)", "a"));
    }

    [Fact]
    public void FlagLikeTextInsideCharacterClass_IsNotAFlag()
    {
        Assert.False(Matches("^[a-z(?m)]+$", "abc\n"));
        Assert.True(Matches("^[a-z(?m)]+$", "abc(?m)"));
    }

    [Fact]
    public void MultilineFlag_EndsWithItsEnclosingGroup()
    {
        Assert.False(Matches("((?m)a)b$", "ab\n"));
        Assert.True(Matches("((?m)a)b$", "ab"));
    }

    // --- a line begins after a line feed and ends before one, under the `m` flag only ---

    [Theory]
    [InlineData("^$", "\n", false)]
    [InlineData("a$", "a\n", false)]
    [InlineData("^b", "a\nb", false)]
    [InlineData("(?m)a$", "a\n", true)]
    [InlineData("(?m)^b", "a\nb", true)]
    [InlineData("(?m)^$", "a\n", true)]
    [InlineData("(?m)^$", "a", false)]
    [InlineData("(?m)a$\n^b", "a\nb", true)]
    [InlineData("(?m)a$", "a\r\n", false)]
    [InlineData(@"(?m)\Ab", "a\nb", false)]
    [InlineData(@"(?m)a\z", "a\nb", false)]
    [InlineData("a.b", "a\nb", false)]
    [InlineData("(?s)a.b", "a\nb", true)]
    [InlineData("a[^x]b", "a\nb", true)]
    public void LineAnchorsAndDot_FollowTheFlags(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, Matches(pattern, value));
    }

    [Theory]
    [InlineData(@"\b", "", false)]
    [InlineData(@"\B", "", true)]
    [InlineData(@"\b", "\u00e9", false)]
    [InlineData(@"\B", "\u00e9", true)]
    [InlineData(@"a\b", "a\u00e9", true)]
    [InlineData(@"\Ba", "\u00e9a", false)]
    [InlineData(@"^\b", "a", true)]
    [InlineData(@"\b$", "a", true)]
    public void WordBoundary_IsBetweenAnAsciiWordCharacterAndWhatIsNotOne(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, Matches(pattern, value));
    }

    // --- '-' inside a class: ranges form only between two single characters ---

    [Fact]
    public void DashAfterShorthandClass_IsLiteral()
    {
        Assert.True(Matches(@"^[\w-~]+$", "a-~_"));
        Assert.False(Matches(@"^[\w-~]+$", "|"));
        Assert.False(Matches(@"^[\w-~]+$", "{"));
        Assert.False(Matches(@"^[\w-~]+$", "`"));
    }

    [Fact]
    public void DashAfterShorthandClass_BeforeSpace_IsLiteral()
    {
        // Handed to .NET verbatim this class is a reversed range and rejects every value.
        Assert.True(Matches(@"^[\w- ]+$", "a b-c"));
        Assert.False(Matches(@"^[\w- ]+$", "|"));
    }

    [Fact]
    public void DashAfterPosixClass_IsLiteral()
    {
        Assert.True(Matches("^[[:blank:]-~]+$", "\t -~"));
        Assert.False(Matches("^[[:blank:]-~]+$", "0"));
        Assert.False(Matches("^[[:space:]-~]+$", "0"));
        Assert.False(Matches(@"^[[:cntrl:]-\xFF]+$", "\u0090"));
        Assert.True(Matches(@"^[[:cntrl:]-\xFF]+$", "-\u00FF\t"));
    }

    [Fact]
    public void ClassSubtractionSyntax_HasNoSpecialMeaning()
    {
        // .NET reads -[...] as class subtraction; RE2 ends the class at the first ']'.
        Assert.True(Matches("^[a-c-[b]]$", "a]"));
        Assert.True(Matches("^[a-c-[b]]$", "b]"));
        Assert.False(Matches("^[a-c-[b]]$", "a"));
    }

    [Fact]
    public void ReversedRange_IsRejected()
    {
        AssertRejected("^[z-a]$");
    }

    [Fact]
    public void RangeWithClassEndpoint_IsRejected()
    {
        AssertRejected(@"^[a-\d]$");
    }

    [Theory]
    [InlineData("^[]a]+$", "]a", true)]
    [InlineData("^[^]a]$", "b", true)]
    [InlineData("^[a-]+$", "a-", true)]
    [InlineData("^[-a]+$", "a-", true)]
    [InlineData("^[[:alpha]+$", "[:alph", true)]
    [InlineData(@"^[a\]]+$", "a]", true)]
    public void BracketAndDashWhereTheyCannotEndOrSpan_AreMembers(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, Matches(pattern, value));
    }

    // --- RE2's own spellings ---

    [Fact]
    public void OctalEscape_IsACharacterCode_AndThereIsNoBackreference()
    {
        Assert.True(Matches(@"^\101$", "A"));
        Assert.True(Matches(@"^\012$", "\n"));
        Assert.True(Matches(@"^\0$", "\0"));
        AssertRejected(@"^(a)\1$");
    }

    [Fact]
    public void BracedHexEscape_IsACodePoint()
    {
        Assert.True(Matches(@"^\x{61}$", "a"));
        Assert.False(Matches(@"^\x{61}$", "b"));
        Assert.True(Matches(@"^\x{1F600}$", "\U0001F600"));
    }

    [Fact]
    public void QuotedText_IsLiteral()
    {
        Assert.True(Matches(@"^\Qa.b\E$", "a.b"));
        Assert.False(Matches(@"^\Qa.b\E$", "axb"));
        Assert.True(Matches(@"^\Qa+\E$", "a+"));
    }

    [Fact]
    public void NamedGroup_IsReadInBothSpellings()
    {
        Assert.True(Matches("^(?P<x>a)b$", "ab"));
        Assert.True(Matches("^(?<x>a)b$", "ab"));
    }

    // --- constructs RE2 rejects are rejected, not compiled with .NET meanings ---

    [Theory]
    [InlineData("^(?=a)a$")]     // lookahead
    [InlineData("^(?!b)a$")]     // negative lookahead
    [InlineData("^(?<=a)b$")]    // lookbehind
    [InlineData("^(?<!a)b$")]    // negative lookbehind
    [InlineData("^a(?#note)b$")] // comment group
    [InlineData(@"^a\Z")]        // \Z is .NET-only
    [InlineData(@"^[\b]$")]      // backspace class member is .NET-only
    [InlineData(@"^a\8$")]       // \8 is not an octal escape
    [InlineData("^(?xi)a$")]     // x is not an RE2 flag
    [InlineData(@"\C")]          // any byte
    [InlineData(@"\E")]          // \E closes nothing
    [InlineData(@"\e")]
    [InlineData(@"\x4")]
    [InlineData(@"\x{}")]
    [InlineData(@"\x{110000}")]
    [InlineData("\\é")]
    [InlineData("\\")]
    [InlineData("[a")]
    [InlineData("[]")]
    [InlineData("[[:foo:]]")]
    [InlineData(@"[\Q]")]
    [InlineData("a)")]
    [InlineData("(?i-)")]
    [InlineData("(?-)")]
    [InlineData("(?P<n-1>a)")]
    [InlineData("(?P=n)")]
    public void WhatRe2DoesNotHave_IsRejected(string pattern)
    {
        AssertRejected(pattern);
    }

    [Theory]
    [InlineData("a**")]
    [InlineData("a*??")]
    [InlineData("a{2}{3}")]
    [InlineData("a{2}*")]
    [InlineData("*a")]
    [InlineData("(*a)")]
    [InlineData("a|*")]
    [InlineData("(?i)*")]
    [InlineData("a{3,1}")]
    [InlineData("a{1001}")]
    [InlineData("(a{2}){501}")]
    [InlineData("((a{10}){10}){11}")]
    [InlineData("(a{2,}){501}")]
    public void RepetitionWithoutAnArgumentOrPastTheMostCopies_IsRejected(string pattern)
    {
        AssertRejected(pattern);
    }

    [Theory]
    [InlineData("^a{,3}$", "a{,3}", true)]
    [InlineData("^a{01}$", "a{01}", true)]
    [InlineData("^a(?i)*$", "aaa", true)]
    [InlineData("^a*(?i)*$", "aaa", true)]
    [InlineData(@"^a\Q\E*$", "aaa", true)]
    [InlineData("^(?:)*$", "", true)]
    [InlineData("^(|a)+$", "aa", true)]
    [InlineData("^(a||b)$", "", true)]
    [InlineData("(?)", "", true)]
    [InlineData("(?P<n>a)(?P<n>b)", "ab", true)]
    [InlineData(@"^\Qa.b", "a.b", true)]
    [InlineData("(a{2}){500}", "", false)]
    [InlineData("((a{1000}){0}){1000}", "", true)]
    [InlineData("(a*){1000}", "", true)]
    public void OddButValidPattern_IsReadAsRe2ReadsIt(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, Matches(pattern, value));
    }

    // --- RE2 matches code points; .NET matches UTF-16 code units ---

    [Fact]
    public void Dot_MatchesOneSupplementaryCharacter()
    {
        // U+1F600 is one code point to RE2 and two code units to .NET.
        Assert.True(Matches("^.$", "\U0001F600"));
        Assert.False(Matches("^..$", "\U0001F600"));
        Assert.True(Matches("^.{3}$", "a\U0001F600b"));
        Assert.False(Matches("^.{2}$", "a\U0001F600b"));
    }

    [Fact]
    public void Dot_ExcludesNewlineUnlessDotAll()
    {
        Assert.False(Matches("^a.b$", "a\nb"));
        Assert.True(Matches("(?s)^a.b$", "a\nb"));
        Assert.True(Matches("(?s:a.b)", "a\nb"));
        Assert.False(Matches("(?s:a)a.b", "aa\nb"));
        Assert.False(Matches("(?s)(?-s)a.b", "a\nb"));
        Assert.True(Matches("(?is)^A.B$", "a\nb"));
    }

    [Fact]
    public void SupplementaryCharacterInThePattern_IsOneCharacter()
    {
        // A quantifier applies to the whole character, not to the second half of its pair.
        Assert.True(Matches("^\U0001F600*$", ""));
        Assert.True(Matches("^\U0001F600*$", "\U0001F600\U0001F600"));
        Assert.True(Matches("^a\U0001F600?b$", "ab"));
        Assert.True(Matches("^\U0001F600{2}$", "\U0001F600\U0001F600"));
        Assert.False(Matches("^\U0001F600{2}$", "\U0001F600"));
        Assert.True(Matches("\U0001F600*[^a]", "\n"));
        Assert.True(Matches("^\\Qa\U0001F600\\E+$", "a\U0001F600\U0001F600"));
        Assert.False(Matches("^\\Qa\U0001F600\\E+$", "a\U0001F600a\U0001F600"));
    }

    [Fact]
    public void SupplementaryCharacterInACharacterClass_IsOneMember()
    {
        Assert.True(Matches("^[ab\U0001F600]$", "\U0001F600"));
        Assert.False(Matches("^[^\U0001F600]$", "\U0001F600"));
        Assert.True(Matches("^[^\U0001F600]$", "a"));
        Assert.True(Matches("^[a-\U0001F600]$", "\U0001F5FF"));
        Assert.False(Matches("^[a-\U0001F600]$", "\U0001F601"));
        Assert.True(Matches(@"^[\x{1F600}]$", "\U0001F600"));
    }

    [Fact]
    public void LoneSurrogate_IsTheReplacementCharacterInTheInput_AndNotAPattern()
    {
        // Encoded for RE2 a lone surrogate is U+FFFD; a pattern that holds one is not text.
        Assert.True(Matches("^.$", "\uD800"));
        Assert.True(Matches(@"^\x{FFFD}$", "\uDC00"));
        Assert.False(Matches(@"\p{Cs}", "\uD800"));
        Assert.True(Matches("^..$", "\uDC00\uD800"));
        AssertRejected("a\uD800");
    }

    [Fact]
    public void SurrogateWrittenAsACodePoint_IsInNoText()
    {
        Assert.False(Matches(@"\x{D800}", "\uD800"));
        Assert.False(Matches(@"\x{D800}", "\uFFFD"));
        Assert.False(Matches(@"^[\x{D800}-\x{DFFF}]$", "\uFFFD"));
        Assert.True(Matches(@"^[\x{D800}-\x{E000}]$", "\uE000"));
        Assert.True(Matches(@"^[^\x{D800}]$", "\uD800"));
    }

    [Fact]
    public void NonWordBoundary_IsNotInsideASupplementaryCharacter()
    {
        // Every position RE2 sees in these is a boundary: between the halves of a pair it sees none.
        Assert.False(Matches(@"\B", "_\U0001F600_"));
        Assert.False(Matches(@"\B", "a\U0001D4B3A"));
        Assert.True(Matches(@"\B", "\U0001F600\U0001F600"));
        Assert.True(Matches(@"^\B.\B$", "\U0001F600"));
    }

    [Fact]
    public void NegatedCategory_MatchesOneSupplementaryCharacter()
    {
        Assert.True(Matches(@"^\P{L}$", "\U0001F600"));
        Assert.False(Matches(@"^\P{L}{2}$", "\U0001F600"));
        Assert.True(Matches(@"^\P{L}{3}$", "1\U0001F600-"));
        Assert.False(Matches(@"^\P{L}$", "a"));
        Assert.True(Matches(@"^\P{L}$", "\n"));
        Assert.True(Matches(@"^[\P{L}a]$", "a"));
        Assert.False(Matches(@"^[\P{L}a]$", "b"));
        Assert.True(Matches(@"^[\P{L}a]$", "1"));
    }

    // --- a Unicode class holds the code points of its category or script, above U+FFFF too ---

    [Fact]
    public void Category_HoldsSupplementaryCharacters()
    {
        // U+20BB7 is a letter and U+E0041 a format character.
        Assert.True(Matches(@"^\p{L}$", "\U00020BB7"));
        Assert.False(Matches(@"^\P{L}$", "\U00020BB7"));
        Assert.True(Matches(@"^\p{L}+$", "a\U00020BB7\u00e9"));
        Assert.True(Matches(@"^\p{Cf}$", "\U000E0041"));
        Assert.False(Matches(@"^\P{Cf}$", "\U000E0041"));
        Assert.False(Matches(@"^[^\p{Cf}]$", "\U000E0041"));
        Assert.True(Matches(@"^\p{C}$", "\U000E0041"));
        Assert.False(Matches(@"\p{Cs}", "a\U0001F600"));
    }

    [Theory]
    [InlineData(@"^\pL$", "a", true)]
    [InlineData(@"^\pL$", "1", false)]
    [InlineData(@"^\PL$", "1", true)]
    [InlineData(@"^\pN$", "\u0661", true)]
    [InlineData(@"^\p{Greek}+$", "\u03b1\u03b2", true)]
    [InlineData(@"^\p{greek}+$", "\u03b1\u03b2", true)]
    [InlineData(@"^\p{Greek}+$", "ab", false)]
    [InlineData(@"^\p{Han}$", "\u6f22", true)]
    [InlineData(@"^\p{Letter}$", "a", true)]
    [InlineData(@"^\p{uppercase letter}$", "A", true)]
    [InlineData(@"^\p{Uppercase_Letter}$", "a", false)]
    [InlineData(@"^\p{^L}$", "1", true)]
    [InlineData(@"^\p{^L}$", "a", false)]
    [InlineData(@"^\P{^L}$", "a", true)]
    [InlineData(@"^\p{Any}$", "\U0010FFFF", true)]
    [InlineData(@"^\p{Assigned}$", "\u0378", false)]
    [InlineData(@"^\p{Cn}$", "\u0378", true)]
    [InlineData(@"^\p{C}$", "\u0378", true)]
    [InlineData(@"^\p{Co}$", "\uE000", true)]
    [InlineData(@"^\p{ASCII}$", "\u00e9", false)]
    [InlineData(@"^\p{LC}$", "\u01c5", true)]
    [InlineData(@"^\p{LC}$", "\u6f22", false)]
    public void UnicodeClass_IsNamedAsRe2NamesIt(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, Matches(pattern, value));
    }

    [Theory]
    [InlineData(@"\p{Foo}")]
    [InlineData(@"\p{}")]
    [InlineData(@"\p")]
    [InlineData("\\pé")]
    [InlineData(@"\p{L")]
    public void UnicodeClassWithoutAName_IsRejected(string pattern)
    {
        AssertRejected(pattern);
    }

    [Fact]
    public void NegatedClass_MatchesOneSupplementaryCharacter()
    {
        Assert.True(Matches("^[^a]$", "\U0001F600"));
        Assert.False(Matches("^[^a]{2}$", "\U0001F600"));
        Assert.True(Matches(@"^\W$", "\U0001F600"));
        Assert.False(Matches(@"^\W\W$", "\U0001F600"));
        Assert.True(Matches("^[^a]$", "\n")); // RE2's negated class includes newline
    }

    // --- (?i) is simple case folding ---

    [Fact]
    public void CaseInsensitiveFlag_FoldsClassesAndCharacters()
    {
        Assert.True(Matches("(?i)^[a-z0-9]+$", "ABC123"));
        Assert.False(Matches("^[a-z0-9]+$", "ABC123"));
        Assert.True(Matches("(?i)^[A-Z]+$", "abc"));
        Assert.True(Matches(@"(?i)^\p{Lu}$", "a"));
        Assert.False(Matches(@"(?i)^\P{Lu}$", "a"));
        Assert.True(Matches("(?i-m:a)", "A"));
    }

    [Theory]
    // k, K and the Kelvin sign fold to one another, and so do s, S and the long s.
    [InlineData("(?i)^k$", "\u212A", true)]
    [InlineData(@"(?i)^\x{212A}$", "k", true)]
    [InlineData("(?i)^s$", "\u017F", true)]
    [InlineData("(?i)^[k]$", "\u212A", true)]
    [InlineData("(?i)^[^k]$", "\u212A", false)]
    [InlineData(@"(?i)^\w$", "\u017F", true)]
    [InlineData(@"(?i)^\W$", "\u017F", false)]
    [InlineData(@"^\W$", "\u017F", true)]
    [InlineData("(?i)^\u03c3$", "\u03c2", true)]
    [InlineData("(?i)^\u03c3$", "\u03a3", true)]
    [InlineData("(?i)^\u00df$", "\u1E9E", true)]
    // Folding is of one character to one character.
    [InlineData("(?i)^stra\u00dfe$", "STRASSE", false)]
    [InlineData("(?i)^i$", "\u0130", false)]
    public void CaseInsensitiveFlag_FoldsAsUnicodeSimpleCaseFolding(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, Matches(pattern, value));
    }

    [Theory]
    [InlineData(@"^\w+$", "abc_1", true)]
    [InlineData(@"^\*\\$", @"*\", true)]
    [InlineData(@"^[\x00-\x7F]+$", "ascii only", true)]
    [InlineData(@"^[\x00-\x7F]+$", "café", false)]
    [InlineData("^[^\u0000-\u0008\u000A-\u001F\u007F]*$", "x y", true)]
    [InlineData("^[^\u0000-\u0008\u000A-\u001F\u007F]*$", "x\ny", false)]
    public void ProtovalidateStandardPatterns_Match(string pattern, string value, bool expected)
    {
        // Patterns used by buf.validate's own standard rules (header names/values, etc.).
        Assert.Equal(expected, Matches(pattern, value));
    }

    // --- what compiling a pattern may take ---

    [Fact]
    public void PatternPastTheMostCompilingMayTake_IsRejected()
    {
        var compiled = Re2Pattern.Get(string.Concat(Enumerable.Repeat(".{1000}", 1200)), out var cost);

        Assert.Null(compiled.Program);
        Assert.Equal("the pattern is too large", compiled.Error);
        Assert.InRange(cost, Re2Cost.Max, Re2Cost.Max + 10);
    }

    [Fact]
    public void FoldedSetsPastTheMostCompilingMayTake_AreRejected()
    {
        var compiled = Re2Pattern.Get("(?i)" + string.Concat(Enumerable.Repeat(@"[\pL\pN]", 400)), out var cost);

        Assert.Null(compiled.Program);
        Assert.InRange(cost, Re2Cost.Max, Re2Cost.Max + 20_000);
    }

    [Theory]
    [InlineData("star")]
    [InlineData("alternate")]
    [InlineData("count")]
    public void DeeplyNestedPattern_DoesNotUseTheStack(string shape)
    {
        string Nested(int depth) => shape switch
        {
            "star" => new string('(', depth) + "a" + string.Concat(Enumerable.Repeat(")*", depth)),
            "alternate" => string.Concat(Enumerable.Repeat("(?:b|", depth)) + "a" + new string(')', depth),
            _ => new string('(', depth) + "a" + string.Concat(Enumerable.Repeat("){1}", depth)),
        };

        // On the smallest stack a thread can have, recursion over the nesting would end the process.
        bool? matched = null;
        string? tooDeep = null;
        var thread = new Thread(() =>
        {
            matched = Matches(Nested(Re2Parser.MaxHeight - 1), "a");
            tooDeep = Re2Pattern.Get(Nested(Re2Parser.MaxHeight), out _).Error;
        }, 64 * 1024);
        thread.Start();
        thread.Join();

        Assert.True(matched);
        Assert.Equal("the pattern nests too deeply", tooDeep);
    }

    [Fact]
    public void InvalidPattern_FailsTheSameWayWhenAskedTwice()
    {
        // Failures are cached like successes; the second lookup must not bypass the error.
        AssertRejected(@"^\x{$");
        AssertRejected(@"^\x{$");
    }

    // --- what the cache keeps ---

    [Theory]
    [InlineData(5000, 20)]
    [InlineData(400, 10_000)]
    public void ManyPatterns_AreKeptOnlyUpToTheBounds(int count, int length)
    {
        for (int i = 0; i < count; i++)
        {
            Re2Pattern.Get("^" + i.ToString("D8") + new string('a', length - 9), out _);
            var (patterns, weight) = Re2Pattern.Cached;
            Assert.InRange(patterns, 0, 1024);
            Assert.InRange(weight, 0, 1 << 20);
        }
    }

    [Fact]
    public void PatternInUse_ComesBackAfterTheCacheWasEmptied()
    {
        var before = Re2Pattern.Get("^in-use-[a-z]+$", out _);
        for (int i = 0; i < 2000; i++)
        {
            Re2Pattern.Get("^made-up-" + i + "$", out _);
        }

        var after = Re2Pattern.Get("^in-use-[a-z]+$", out var cost);

        Assert.NotSame(before, after);
        Assert.True(cost > 0);
        Assert.Same(after, Re2Pattern.Get("^in-use-[a-z]+$", out _));
        Assert.True(after.Program!.IsMatch("in-use-abc"));
    }

    [Fact]
    public void PatternHeavierThanTheCache_IsCompiledForEachUse()
    {
        var pattern = "^" + new string('a', 400_000) + "$";

        var first = Re2Pattern.Get(pattern, out var firstCost);
        var second = Re2Pattern.Get(pattern, out var secondCost);

        Assert.NotNull(first.Program);
        Assert.NotSame(first, second);
        Assert.True(first.Weight > 1 << 20);
        Assert.Equal(firstCost, secondCost);
    }

    [Fact]
    public void InvalidPattern_IsKeptToo()
    {
        var first = Re2Pattern.Get("^kept-invalid-([", out _);
        var second = Re2Pattern.Get("^kept-invalid-([", out var cost);

        Assert.Same(first, second);
        Assert.Null(second.Program);
        Assert.Equal(0, cost);
    }
}
