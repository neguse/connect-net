using System;
using System.Buffers;
using System.Collections.Generic;

namespace ConnectNet.Validation.Internal.Re2;

/// <summary>
/// A compiled pattern: the instructions of an automaton, run over every way the input could
/// match at once. The work of a match is at most the length of the input times the number
/// of instructions, whatever the pattern and the input are.
/// </summary>
internal sealed class Re2Program
{
    private enum Op
    {
        /// <summary>Takes the code point <see cref="Instruction.X"/> and goes on to the next instruction.</summary>
        Rune,
        /// <summary>Takes a code point of the set numbered <see cref="Instruction.X"/> and goes on to the next instruction.</summary>
        Set,
        /// <summary>Goes on to the next instruction where the condition <see cref="Instruction.X"/> holds.</summary>
        Assert,
        /// <summary>Goes on at <see cref="Instruction.X"/>.</summary>
        Jump,
        /// <summary>Goes on at <see cref="Instruction.X"/> and at <see cref="Instruction.Y"/>.</summary>
        Split,
        Match,
    }

    private struct Instruction
    {
        public Op Op;
        public int X;
        public int Y;
    }

    private readonly Instruction[] _instructions;
    private readonly int[][] _sets;

    // Every match begins at the start of the text, so no other position is tried.
    private readonly bool _anchored;

    private Re2Program(Instruction[] instructions, int[][] sets)
    {
        _instructions = instructions;
        _sets = sets;
        for (var pc = 0; instructions[pc].Op == Op.Assert && !_anchored; pc++)
            _anchored = instructions[pc].X == (int)Re2Assert.BeginText;
    }

    /// <summary>
    /// Compiles a pattern. Returns null, and why in <paramref name="error"/>, for a pattern
    /// that is not RE2 or is too large. <paramref name="cost"/> is what the attempt took.
    /// </summary>
    public static Re2Program? Compile(string pattern, out string? error, out int cost)
    {
        var total = new Re2Cost();
        try
        {
            var emitter = new Emitter(total);
            emitter.Emit(new Re2Parser(pattern, total).Parse());
            emitter.Add(Op.Match);
            error = null;
            return new Re2Program(emitter.Instructions(), emitter.Sets());
        }
        catch (Re2SyntaxException e)
        {
            error = e.Message;
            return null;
        }
        finally
        {
            cost = total.Total;
        }
    }

    /// <summary>The number of instructions.</summary>
    public int Size => _instructions.Length;

    /// <summary>Whether the pattern matches somewhere in the input.</summary>
    public bool IsMatch(string input) => IsMatch(input, long.MaxValue, out _);

    /// <summary>
    /// Whether the pattern matches somewhere in the input. <paramref name="steps"/> is the
    /// work done. The match stops once it has done more than <paramref name="maxSteps"/>,
    /// and its answer then means nothing.
    /// </summary>
    public bool IsMatch(string input, long maxSteps, out long steps)
    {
        var size = _instructions.Length;
        var buffer = ArrayPool<int>.Shared.Rent(5 * size + 1);
        try
        {
            var run = new Run(this, input, buffer);
            var matched = run.IsMatch(maxSteps);
            steps = run.Steps;
            return matched;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(buffer);
        }
    }

    // The instructions reached at one position of the input, each once: what is in
    // `dense` up to the count, with `sparse` saying where. Neither array needs clearing.
    private ref struct Reached
    {
        public Span<int> Dense;
        public Span<int> Sparse;
        public int Count;

        public bool Add(int pc)
        {
            var at = Sparse[pc];
            if ((uint)at < (uint)Count && Dense[at] == pc)
                return false;
            Sparse[pc] = Count;
            Dense[Count++] = pc;
            return true;
        }
    }

    private ref struct Run
    {
        private readonly Re2Program _program;
        private readonly string _input;
        private Reached _here;
        private Reached _next;
        private readonly Span<int> _pending;

        public long Steps;

        public Run(Re2Program program, string input, int[] buffer)
        {
            _program = program;
            _input = input;
            var size = program._instructions.Length;
            _here = new Reached { Dense = buffer.AsSpan(0, size), Sparse = buffer.AsSpan(size, size) };
            _next = new Reached { Dense = buffer.AsSpan(2 * size, size), Sparse = buffer.AsSpan(3 * size, size) };
            _pending = buffer.AsSpan(4 * size, size + 1);
            Steps = 0;
        }

        public bool IsMatch(long maxSteps)
        {
            var instructions = _program._instructions;
            var sets = _program._sets;
            var position = 0;
            var before = -1;
            var at = CodePointAt(position, out var width);
            if (Reach(ref _here, 0, before, at))
                return true;

            while (at >= 0 && Steps <= maxSteps)
            {
                position += width;
                before = at;
                at = CodePointAt(position, out width);

                _next.Count = 0;
                for (var k = 0; k < _here.Count; k++)
                {
                    var pc = _here.Dense[k];
                    var taken = instructions[pc].Op switch
                    {
                        Op.Rune => instructions[pc].X == before,
                        Op.Set => Re2CharSet.Contains(sets[instructions[pc].X], before),
                        _ => false,
                    };
                    if (taken && Reach(ref _next, pc + 1, before, at))
                        return true;
                }

                if (!_program._anchored)
                {
                    if (Reach(ref _next, 0, before, at))
                        return true;
                }
                else if (_next.Count == 0)
                {
                    return false;
                }

                var swap = _here;
                _here = _next;
                _next = swap;
            }
            return false;
        }

        // The code point at a position, a lone surrogate being U+FFFD as it is when the
        // text is encoded, or -1 at the end of the input.
        private int CodePointAt(int position, out int width)
        {
            width = 1;
            if (position >= _input.Length)
                return -1;
            var c = _input[position];
            if (!char.IsSurrogate(c))
                return c;
            if (char.IsSurrogatePair(_input, position))
            {
                width = 2;
                return char.ConvertToUtf32(c, _input[position + 1]);
            }
            return 0xFFFD;
        }

        // Adds an instruction and everything it leads to without taking input, at a
        // position between the code points `before` and `at`. True when that reaches a match.
        private bool Reach(ref Reached reached, int start, int before, int at)
        {
            var instructions = _program._instructions;
            var pending = _pending;
            var count = 0;
            pending[count++] = start;
            while (count > 0)
            {
                var pc = pending[--count];
                if (!reached.Add(pc))
                    continue;
                Steps++;
                switch (instructions[pc].Op)
                {
                    case Op.Match:
                        return true;
                    case Op.Jump:
                        pending[count++] = instructions[pc].X;
                        break;
                    case Op.Split:
                        pending[count++] = instructions[pc].Y;
                        pending[count++] = instructions[pc].X;
                        break;
                    case Op.Assert:
                        if (Holds((Re2Assert)instructions[pc].X, before, at))
                            pending[count++] = pc + 1;
                        break;
                }
            }
            return false;
        }

        private static bool Holds(Re2Assert assert, int before, int at) => assert switch
        {
            Re2Assert.BeginText => before < 0,
            Re2Assert.BeginLine => before < 0 || before == '\n',
            Re2Assert.EndText => at < 0,
            Re2Assert.EndLine => at < 0 || at == '\n',
            Re2Assert.WordBoundary => IsWord(before) != IsWord(at),
            _ => IsWord(before) == IsWord(at),
        };

        // A word character is an ASCII letter or digit, or an underscore.
        private static bool IsWord(int c)
            => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';
    }

    // Writes the instructions of a parsed pattern. An instruction that takes input goes on
    // to the one written after it, so a sequence is its parts one after the other. The
    // pattern is walked with a list of what is left to write instead of by recursion, so
    // that its nesting does not use the stack.
    private sealed class Emitter
    {
        private enum Step
        {
            /// <summary>Write a node.</summary>
            Node,
            /// <summary>Write x*: jump test; body: x; test: split body, end; end:</summary>
            Star,
            /// <summary>Write x+: body: x; split body, end; end:</summary>
            Plus,
            /// <summary>After the body at <see cref="Work.A"/>: the split that repeats it, which the jump at <see cref="Work.B"/> goes to.</summary>
            LoopEnd,
            /// <summary>Write x <see cref="Work.A"/> times.</summary>
            Copies,
            /// <summary>
            /// Write x up to <see cref="Work.A"/> more times, each only after the one before:
            /// (x(x(x)?)?)?. The splits written so far wait for the end in a chain from <see cref="Work.B"/>.
            /// </summary>
            Optional,
            /// <summary>
            /// Write the branch numbered <see cref="Work.A"/> of a|b|c and those after it:
            /// split L1, L2; L1: a; jump end; L2: split L3, L4; L3: b; jump end; L4: c; end:
            /// The jumps written so far wait for the end in a chain from <see cref="Work.B"/>.
            /// </summary>
            Branch,
            /// <summary>After the branch <see cref="Work.A"/>, which the split at <see cref="Work.C"/> began.</summary>
            BranchEnd,
            /// <summary>After the last branch.</summary>
            AlternateEnd,
        }

        private struct Work
        {
            public Step Step;
            public Re2Node Node;
            public int A;
            public int B;
            public int C;
        }

        // No instruction: the end of a chain.
        private const int None = -1;

        private readonly Re2Cost _cost;
        private readonly Stack<Work> _work = new();
        private Instruction[] _instructions = new Instruction[16];
        private int[][] _sets = new int[4][];
        private int _count;
        private int _setCount;

        public Emitter(Re2Cost cost) => _cost = cost;

        public Instruction[] Instructions() => _instructions.AsSpan(0, _count).ToArray();

        public int[][] Sets() => _sets.AsSpan(0, _setCount).ToArray();

        public int Add(Op op, int x = 0, int y = 0)
        {
            _cost.Add(1);
            if (_count == _instructions.Length)
                Array.Resize(ref _instructions, 2 * _count);
            _instructions[_count] = new Instruction { Op = op, X = x, Y = y };
            return _count++;
        }

        public void Emit(Re2Node pattern)
        {
            Push(Step.Node, pattern);
            while (_work.TryPop(out var work))
            {
                var node = work.Node;
                switch (work.Step)
                {
                    case Step.Node:
                        EmitNode(node);
                        break;
                    case Step.Star:
                        var enter = Add(Op.Jump);
                        Push(Step.LoopEnd, node, _count, enter);
                        Push(Step.Node, node);
                        break;
                    case Step.Plus:
                        Push(Step.LoopEnd, node, _count, None);
                        Push(Step.Node, node);
                        break;
                    case Step.LoopEnd:
                        var loop = Add(Op.Split, work.A);
                        _instructions[loop].Y = _count;
                        if (work.B != None)
                            _instructions[work.B].X = loop;
                        break;
                    case Step.Copies:
                        if (work.A > 0)
                        {
                            Push(Step.Copies, node, work.A - 1);
                            Push(Step.Node, node);
                        }
                        break;
                    case Step.Optional:
                        if (work.A > 0)
                        {
                            var skip = Add(Op.Split, y: work.B);
                            _instructions[skip].X = _count;
                            Push(Step.Optional, node, work.A - 1, skip);
                            Push(Step.Node, node);
                            break;
                        }
                        for (var split = work.B; split != None;)
                        {
                            var next = _instructions[split].Y;
                            _instructions[split].Y = _count;
                            split = next;
                        }
                        break;
                    case Step.Branch:
                        if (work.A == node.Subs.Length - 1)
                        {
                            Push(Step.AlternateEnd, node, 0, work.B);
                        }
                        else
                        {
                            var split = Add(Op.Split);
                            _instructions[split].X = _count;
                            Push(Step.BranchEnd, node, work.A, work.B, split);
                        }
                        Push(Step.Node, node.Subs[work.A]);
                        break;
                    case Step.BranchEnd:
                        var jump = Add(Op.Jump, work.B);
                        _instructions[work.C].Y = _count;
                        Push(Step.Branch, node, work.A + 1, jump);
                        break;
                    case Step.AlternateEnd:
                        for (var waiting = work.B; waiting != None;)
                        {
                            var next = _instructions[waiting].X;
                            _instructions[waiting].X = _count;
                            waiting = next;
                        }
                        break;
                }
            }
        }

        private void Push(Step step, Re2Node node, int a = 0, int b = 0, int c = 0)
            => _work.Push(new Work { Step = step, Node = node, A = a, B = b, C = c });

        private void EmitNode(Re2Node node)
        {
            switch (node.Kind)
            {
                case Re2NodeKind.Empty:
                    break;
                case Re2NodeKind.Rune:
                    Add(Op.Rune, node.Rune);
                    break;
                case Re2NodeKind.Set:
                    if (_setCount == _sets.Length)
                        Array.Resize(ref _sets, 2 * _setCount);
                    _sets[_setCount] = node.Set;
                    Add(Op.Set, _setCount++);
                    break;
                case Re2NodeKind.Assert:
                    Add(Op.Assert, (int)node.Assert);
                    break;
                case Re2NodeKind.Concat:
                    for (var i = node.Subs.Length - 1; i >= 0; i--)
                        Push(Step.Node, node.Subs[i]);
                    break;
                case Re2NodeKind.Alternate:
                    Push(Step.Branch, node, 0, None);
                    break;
                case Re2NodeKind.Star:
                    Push(Step.Star, node.Subs[0]);
                    break;
                case Re2NodeKind.Plus:
                    Push(Step.Plus, node.Subs[0]);
                    break;
                case Re2NodeKind.Quest:
                    Push(Step.Optional, node.Subs[0], 1, None);
                    break;
                case Re2NodeKind.Repeat:
                    // What is pushed last is written first.
                    var sub = node.Subs[0];
                    if (node.Max >= 0)
                    {
                        Push(Step.Optional, sub, node.Max - node.Min, None);
                        Push(Step.Copies, sub, node.Min);
                    }
                    else
                    {
                        // x{n,} is n - 1 times x and then x+, and x{0,} is x*.
                        Push(node.Min == 0 ? Step.Star : Step.Plus, sub);
                        Push(Step.Copies, sub, node.Min - 1);
                    }
                    break;
            }
        }
    }
}
