using System;
using System.Collections.Generic;

namespace ConnectNet.Validation.Internal.Re2;

/// <summary>
/// Reads a pattern the way Go's regexp package reads it for CEL's <c>matches</c>: RE2 syntax
/// with the Perl extensions, <c>$</c> and <c>^</c> at the ends of the text unless
/// <c>(?m)</c>, a negated class matching a newline, and Unicode classes.
/// </summary>
internal sealed class Re2Parser
{
    /// <summary>The most a counted repetition may repeat, alone or multiplied by those it contains.</summary>
    public const int MaxRepeat = 1000;

    public const int MaxHeight = 1000;

    private static readonly int[] Digit = { '0', '9' };
    private static readonly int[] Space = { '\t', '\n', '\f', '\r', ' ', ' ' };
    private static readonly int[] Word = { '0', '9', 'A', 'Z', '_', '_', 'a', 'z' };
    private static readonly int[] AnyButNewline = { 0, '\n' - 1, '\n' + 1, Re2CharSet.MaxCodePoint };

    private static readonly Dictionary<string, int[]> Posix = new(StringComparer.Ordinal)
    {
        ["alnum"] = new int[] { '0', '9', 'A', 'Z', 'a', 'z' },
        ["alpha"] = new int[] { 'A', 'Z', 'a', 'z' },
        ["ascii"] = new int[] { 0, 0x7F },
        ["blank"] = new int[] { '\t', '\t', ' ', ' ' },
        ["cntrl"] = new int[] { 0, 0x1F, 0x7F, 0x7F },
        ["digit"] = new int[] { '0', '9' },
        ["graph"] = new int[] { '!', '~' },
        ["lower"] = new int[] { 'a', 'z' },
        ["print"] = new int[] { ' ', '~' },
        ["punct"] = new int[] { '!', '/', ':', '@', '[', '`', '{', '~' },
        ["space"] = new int[] { '\t', '\r', ' ', ' ' },
        ["upper"] = new int[] { 'A', 'Z' },
        ["word"] = new int[] { '0', '9', 'A', 'Z', '_', '_', 'a', 'z' },
        ["xdigit"] = new int[] { '0', '9', 'A', 'F', 'a', 'f' },
    };

    // What has been read of one group, or of the whole pattern: the branches a '|' has
    // closed, and the items of the branch being read.
    private sealed class Frame
    {
        public readonly List<Re2Node> Branches = new();
        public List<Re2Node> Items = new();

        // The flags in force where the group opened, which its end brings back.
        public bool Fold;
        public bool Multiline;
        public bool DotAll;
    }

    private readonly string _p;
    private readonly Re2Cost _cost;
    private readonly Stack<Frame> _enclosing = new();
    private Frame _frame = new();
    private int _i;

    // The flags i, m and s at the current position.
    private bool _fold;
    private bool _multiline;
    private bool _dotAll;

    public Re2Parser(string pattern, Re2Cost cost)
    {
        _p = pattern;
        _cost = cost;
    }

    public Re2Node Parse()
    {
        for (var i = 0; i < _p.Length; i++)
        {
            if (!char.IsSurrogate(_p[i]))
                continue;
            if (!char.IsSurrogatePair(_p, i))
                throw new Re2SyntaxException("the pattern is not well-formed Unicode");
            i++;
        }

        // A repetition operator may not follow another one directly.
        var afterRepeat = false;
        while (_i < _p.Length)
        {
            var repeat = false;
            var c = _p[_i];
            switch (c)
            {
                case '(':
                    if (Peek(1) == '?')
                    {
                        OpenWithFlags();
                    }
                    else
                    {
                        Open();
                        _i++;
                    }
                    break;
                case '|':
                    _frame.Branches.Add(Concat(_frame.Items));
                    _frame.Items = new List<Re2Node>();
                    _i++;
                    break;
                case ')':
                    Close();
                    _i++;
                    break;
                case '^':
                    Add(Assert(_multiline ? Re2Assert.BeginLine : Re2Assert.BeginText));
                    _i++;
                    break;
                case '$':
                    Add(Assert(_multiline ? Re2Assert.EndLine : Re2Assert.EndText));
                    _i++;
                    break;
                case '.':
                    Add(SetNode(_dotAll ? Re2CharSet.Any : AnyButNewline));
                    _i++;
                    break;
                case '[':
                    ParseClass();
                    break;
                case '*':
                case '+':
                case '?':
                    _i++;
                    Repeat(c == '*' ? Re2NodeKind.Star : c == '+' ? Re2NodeKind.Plus : Re2NodeKind.Quest, 0, 0, afterRepeat);
                    repeat = true;
                    break;
                case '{':
                    // Braces that are not a count are the characters they are.
                    if (!TryParseCounts(out var min, out var max, out var end))
                    {
                        Add(Literal('{'));
                        _i++;
                        break;
                    }
                    if (min < 0 || min > MaxRepeat || max > MaxRepeat || (max >= 0 && min > max))
                        throw new Re2SyntaxException("invalid repeat count");
                    _i = end;
                    Repeat(Re2NodeKind.Repeat, min, max, afterRepeat);
                    repeat = true;
                    break;
                case '\\':
                    ParseEscape();
                    break;
                default:
                    Add(Literal(NextCodePoint()));
                    break;
            }
            afterRepeat = repeat;
        }

        if (_enclosing.Count != 0)
            throw new Re2SyntaxException("missing closing )");
        return Alternate(_frame);
    }

    private char Peek(int offset) => _i + offset < _p.Length ? _p[_i + offset] : '\0';

    private int NextCodePoint()
    {
        var c = _p[_i];
        if (char.IsHighSurrogate(c))
        {
            var codePoint = char.ConvertToUtf32(c, _p[_i + 1]);
            _i += 2;
            return codePoint;
        }
        _i++;
        return c;
    }

    // --- nodes ---

    private Re2Node New(Re2Node node)
    {
        _cost.Add(1);
        if (node.Height > MaxHeight)
            throw new Re2SyntaxException("the pattern nests too deeply");
        return node;
    }

    private void Add(Re2Node node) => _frame.Items.Add(node);

    private Re2Node Assert(Re2Assert assert)
        => New(new Re2Node(Re2NodeKind.Assert, Re2Node.NoSubs) { Assert = assert });

    private Re2Node SetNode(int[] set)
        => New(new Re2Node(Re2NodeKind.Set, Re2Node.NoSubs) { Set = set });

    // Under (?i) a character is every character of its orbit.
    private Re2Node Literal(int codePoint)
    {
        if (_fold && Re2Fold.Next(codePoint) != codePoint)
        {
            var ranges = new List<int> { codePoint, codePoint };
            for (var other = Re2Fold.Next(codePoint); other != codePoint; other = Re2Fold.Next(other))
            {
                ranges.Add(other);
                ranges.Add(other);
            }
            return SetNode(SetOf(ranges));
        }
        return New(new Re2Node(Re2NodeKind.Rune, Re2Node.NoSubs) { Rune = codePoint });
    }

    private Re2Node Concat(List<Re2Node> items) => items.Count switch
    {
        0 => New(new Re2Node(Re2NodeKind.Empty, Re2Node.NoSubs)),
        1 => items[0],
        _ => New(new Re2Node(Re2NodeKind.Concat, items.ToArray())),
    };

    private Re2Node Alternate(Frame frame)
    {
        var last = Concat(frame.Items);
        if (frame.Branches.Count == 0)
            return last;
        frame.Branches.Add(last);
        return New(new Re2Node(Re2NodeKind.Alternate, frame.Branches.ToArray()));
    }

    // --- sets ---

    private int[] SetOf(List<int> ranges)
    {
        _cost.Add(ranges.Count);
        return Re2CharSet.Of(ranges);
    }

    private int[] Not(int[] set)
    {
        _cost.Add(set.Length + 2);
        return Re2CharSet.Not(set);
    }

    private int[] Folded(int[] set)
    {
        var ranges = new List<int>(set);
        Re2Fold.AddOrbits(set, ranges);
        _cost.Add(ranges.Count);
        return ranges.Count == set.Length ? set : Re2CharSet.Of(ranges);
    }

    // A set that has a name, as it reads here: under (?i) with every code point that folds
    // to one of its own, and after that its complement when the name is a negated one.
    private int[] Named(int[] set, bool negated)
    {
        if (_fold)
            set = Folded(set);
        return negated ? Not(set) : set;
    }

    private void Append(List<int> ranges, int[] set)
    {
        _cost.Add(set.Length);
        ranges.AddRange(set);
    }

    // --- groups ---

    private void Open()
    {
        _enclosing.Push(_frame);
        _frame = new Frame { Fold = _fold, Multiline = _multiline, DotAll = _dotAll };
    }

    private void Close()
    {
        if (_enclosing.Count == 0)
            throw new Re2SyntaxException("unexpected )");
        var group = _frame;
        var node = Alternate(group);
        _frame = _enclosing.Pop();
        (_fold, _multiline, _dotAll) = (group.Fold, group.Multiline, group.DotAll);
        Add(node);
    }

    // "(?" begins a named group, a group that does not capture, or a change of flags for
    // the rest of the group it is in.
    private void OpenWithFlags()
    {
        var name = Peek(2) == '<' ? _i + 3 : Peek(2) == 'P' && Peek(3) == '<' ? _i + 4 : -1;
        if (name >= 0)
        {
            var close = _p.IndexOf('>', name);
            if (close < 0 || !IsGroupName(_p.AsSpan(name, close - name)))
                throw new Re2SyntaxException("invalid named capture");
            Open();
            _i = close + 1;
            return;
        }

        bool fold = _fold, multiline = _multiline, dotAll = _dotAll;
        bool clearing = false, sawFlag = false;
        for (var j = _i + 2; j < _p.Length; j++)
        {
            switch (_p[j])
            {
                case 'i':
                    fold = !clearing;
                    sawFlag = true;
                    continue;
                case 'm':
                    multiline = !clearing;
                    sawFlag = true;
                    continue;
                case 's':
                    dotAll = !clearing;
                    sawFlag = true;
                    continue;
                case 'U':
                    // Swaps greedy and lazy, which does not change whether there is a match.
                    sawFlag = true;
                    continue;
                case '-' when !clearing:
                    clearing = true;
                    sawFlag = false;
                    continue;
                case ':' or ')' when !clearing || sawFlag:
                    if (_p[j] == ':')
                        Open();
                    (_fold, _multiline, _dotAll) = (fold, multiline, dotAll);
                    _i = j + 1;
                    return;
            }
            break;
        }
        throw new Re2SyntaxException("invalid or unsupported Perl syntax");
    }

    private static bool IsGroupName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty)
            return false;
        foreach (var c in name)
        {
            if (c != '_' && !IsAlphanumeric(c))
                return false;
        }
        return true;
    }

    // --- repetition ---

    private void Repeat(Re2NodeKind kind, int min, int max, bool afterRepeat)
    {
        // A '?' after the operator makes it lazy, which does not change whether there is a match.
        if (Peek(0) == '?')
            _i++;
        if (afterRepeat)
            throw new Re2SyntaxException("invalid nested repetition operator");
        var items = _frame.Items;
        if (items.Count == 0)
            throw new Re2SyntaxException("missing argument to repetition operator");

        var sub = items[^1];
        if (kind != Re2NodeKind.Repeat)
        {
            items[^1] = New(new Re2Node(kind, new[] { sub }));
            return;
        }

        // A repetition without a bound counts as its least; one of no times leaves nothing
        // below it to count.
        var count = max < 0 ? min : max;
        var copies = max == 0 ? 1 : Math.Max(count, 1) * sub.Copies;
        if (copies > MaxRepeat)
            throw new Re2SyntaxException("invalid repeat count");
        items[^1] = New(new Re2Node(kind, new[] { sub }) { Min = min, Max = max, Copies = copies });
    }

    // {n}, {n,} or {n,m} at the cursor. A number too large to be a count is -1.
    private bool TryParseCounts(out int min, out int max, out int end)
    {
        min = max = end = 0;
        var j = _i + 1;
        if (!TryParseCount(ref j, out min) || j >= _p.Length)
            return false;
        if (_p[j] != ',')
        {
            max = min;
        }
        else
        {
            j++;
            if (j >= _p.Length)
                return false;
            if (_p[j] == '}')
                max = -1;
            else if (!TryParseCount(ref j, out max))
                return false;
            else if (max < 0)
                min = -1;
        }
        if (j >= _p.Length || _p[j] != '}')
            return false;
        end = j + 1;
        return true;
    }

    private bool TryParseCount(ref int j, out int count)
    {
        count = 0;
        if (j >= _p.Length || !IsDigit(_p[j]))
            return false;
        if (_p[j] == '0' && j + 1 < _p.Length && IsDigit(_p[j + 1]))
            return false;
        for (; j < _p.Length && IsDigit(_p[j]); j++)
        {
            if (count >= 0)
                count = count >= 100_000_000 ? -1 : count * 10 + (_p[j] - '0');
        }
        return true;
    }

    // --- escapes ---

    private void ParseEscape()
    {
        switch (Peek(1))
        {
            case 'A':
                Add(Assert(Re2Assert.BeginText));
                _i += 2;
                return;
            case 'z':
                Add(Assert(Re2Assert.EndText));
                _i += 2;
                return;
            case 'b':
                Add(Assert(Re2Assert.WordBoundary));
                _i += 2;
                return;
            case 'B':
                Add(Assert(Re2Assert.NoWordBoundary));
                _i += 2;
                return;
            case 'C':
                throw new Re2SyntaxException(@"invalid escape sequence: \C");
            case 'Q':
                ParseQuoted();
                return;
            case 'p' or 'P':
                var (set, negated) = ParseUnicodeName();
                Add(SetNode(Named(set, negated)));
                return;
        }
        if (TryPerlClass(Peek(1), out var perl, out var perlNegated))
        {
            Add(SetNode(Named(perl, perlNegated)));
            _i += 2;
            return;
        }
        Add(Literal(ParseEscapedCodePoint()));
    }

    // \Q...\E: the text up to \E, or to the end of the pattern, is the characters it is.
    private void ParseQuoted()
    {
        _i += 2;
        var close = _p.IndexOf(@"\E", _i, StringComparison.Ordinal);
        var end = close < 0 ? _p.Length : close;
        while (_i < end)
            Add(Literal(NextCodePoint()));
        _i = close < 0 ? _p.Length : close + 2;
    }

    private static bool TryPerlClass(char escape, out int[] set, out bool negated)
    {
        negated = escape is 'D' or 'S' or 'W';
        set = escape switch
        {
            'd' or 'D' => Digit,
            's' or 'S' => Space,
            'w' or 'W' => Word,
            _ => Array.Empty<int>(),
        };
        return set.Length != 0;
    }

    // \pN, \p{Name}, \PN or \P{Name} at the cursor, and \p{^Name} for the complement.
    private (int[] Set, bool Negated) ParseUnicodeName()
    {
        var negated = _p[_i + 1] == 'P';
        var start = _i + 2;
        string name;
        if (start < _p.Length && _p[start] == '{')
        {
            var close = _p.IndexOf('}', start);
            if (close < 0)
                throw new Re2SyntaxException("invalid character class range");
            name = _p.Substring(start + 1, close - start - 1);
            _i = close + 1;
        }
        else
        {
            _i = start;
            name = _i < _p.Length ? char.ConvertFromUtf32(NextCodePoint()) : "";
        }

        if (name.StartsWith('^'))
        {
            negated = !negated;
            name = name.Substring(1);
        }
        if (!Re2Unicode.TryGet(name, out var set, out var complement))
            throw new Re2SyntaxException("invalid character class range: unknown Unicode class");
        return (set, negated != complement);
    }

    // The code point an escape that stands for one character names.
    private int ParseEscapedCodePoint()
    {
        _i++;
        if (_i >= _p.Length)
            throw new Re2SyntaxException("trailing backslash at end of expression");
        var c = _p[_i++];
        switch (c)
        {
            case >= '1' and <= '7' when !IsOctal(Peek(0)):
                // One digit alone would be a backreference, which RE2 does not have.
                break;
            case >= '0' and <= '7':
                var octal = c - '0';
                for (var n = 1; n < 3 && IsOctal(Peek(0)); n++)
                    octal = octal * 8 + (_p[_i++] - '0');
                return octal;
            case 'x':
                var hex = ParseHex();
                if (hex >= 0)
                    return hex;
                break;
            case 'a':
                return '\a';
            case 'f':
                return '\f';
            case 'n':
                return '\n';
            case 'r':
                return '\r';
            case 't':
                return '\t';
            case 'v':
                return '\v';
            default:
                // Punctuation after a backslash is itself.
                if (c < 0x80 && !IsAlphanumeric(c))
                    return c;
                break;
        }
        throw new Re2SyntaxException("invalid escape sequence");
    }

    // The digits after \x: two of them, or any number in braces. -1 when they are neither.
    private int ParseHex()
    {
        if (_i >= _p.Length)
            return -1;
        var c = _p[_i++];
        if (c != '{')
        {
            if (_i >= _p.Length)
                return -1;
            int high = HexDigit(c), low = HexDigit(_p[_i++]);
            return high < 0 || low < 0 ? -1 : high * 16 + low;
        }

        var value = 0;
        var digits = 0;
        while (true)
        {
            if (_i >= _p.Length)
                return -1;
            c = _p[_i++];
            if (c == '}')
                return digits == 0 ? -1 : value;
            var digit = HexDigit(c);
            if (digit < 0)
                return -1;
            value = value * 16 + digit;
            if (value > Re2CharSet.MaxCodePoint)
                return -1;
            digits++;
        }
    }

    // --- character classes ---

    private void ParseClass()
    {
        _i++;
        var negated = Peek(0) == '^';
        if (negated)
            _i++;

        var ranges = new List<int>();
        // A ']' right after the opening is a member, not the end.
        var first = true;
        while (first || Peek(0) != ']')
        {
            first = false;
            if (Peek(0) == '[' && Peek(1) == ':' && TryParsePosixClass(ranges))
                continue;
            if (Peek(0) == '\\')
            {
                if (Peek(1) is 'p' or 'P')
                {
                    var (set, setNegated) = ParseUnicodeName();
                    Append(ranges, Named(set, setNegated));
                    continue;
                }
                if (TryPerlClass(Peek(1), out var perl, out var perlNegated))
                {
                    Append(ranges, Named(perl, perlNegated));
                    _i += 2;
                    continue;
                }
            }

            // One character, or a range when a '-' follows that is not the last member.
            var low = ParseClassCodePoint();
            var high = low;
            if (Peek(0) == '-' && _i + 1 < _p.Length && _p[_i + 1] != ']')
            {
                _i++;
                high = ParseClassCodePoint();
                if (high < low)
                    throw new Re2SyntaxException("invalid character class range");
            }
            ranges.Add(low);
            ranges.Add(high);
        }
        _i++;

        var members = SetOf(ranges);
        if (_fold)
            members = Folded(members);
        Add(SetNode(negated ? Not(members) : members));
    }

    private int ParseClassCodePoint()
    {
        if (_i >= _p.Length)
            throw new Re2SyntaxException("missing closing ]");
        return _p[_i] == '\\' ? ParseEscapedCodePoint() : NextCodePoint();
    }

    // [:name:] or [:^name:] at the cursor. Without a closing ":]" the '[' is a member.
    private bool TryParsePosixClass(List<int> ranges)
    {
        var close = _p.IndexOf(":]", _i + 2, StringComparison.Ordinal);
        if (close < 0)
            return false;
        var name = _p.AsSpan(_i + 2, close - _i - 2);
        var negated = !name.IsEmpty && name[0] == '^';
        if (negated)
            name = name.Slice(1);
        if (!Posix.TryGetValue(name.ToString(), out var set))
            throw new Re2SyntaxException("invalid character class range: unknown POSIX class");
        Append(ranges, Named(set, negated));
        _i = close + 2;
        return true;
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static bool IsOctal(char c) => c is >= '0' and <= '7';

    private static bool IsAlphanumeric(char c) => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static int HexDigit(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };
}
