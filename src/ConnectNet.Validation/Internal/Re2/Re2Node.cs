using System;

namespace ConnectNet.Validation.Internal.Re2;

internal enum Re2NodeKind
{
    /// <summary>Matches the empty string.</summary>
    Empty,
    /// <summary>One code point.</summary>
    Rune,
    /// <summary>One code point of a set.</summary>
    Set,
    /// <summary>A condition on a position, which takes no input.</summary>
    Assert,
    Concat,
    Alternate,
    Star,
    Plus,
    Quest,
    /// <summary>Between <see cref="Re2Node.Min"/> and <see cref="Re2Node.Max"/> times.</summary>
    Repeat,
}

internal enum Re2Assert
{
    BeginText,
    BeginLine,
    EndText,
    EndLine,
    WordBoundary,
    NoWordBoundary,
}

/// <summary>A parsed pattern. Whether a repetition is greedy is not kept: it does not change whether there is a match.</summary>
internal sealed class Re2Node
{
    public static readonly Re2Node[] NoSubs = Array.Empty<Re2Node>();

    public Re2Node(Re2NodeKind kind, Re2Node[] subs)
    {
        Kind = kind;
        Subs = subs;
        foreach (var sub in subs)
        {
            Height = Math.Max(Height, sub.Height);
            Copies = Math.Max(Copies, sub.Copies);
        }
        Height++;
    }

    public Re2NodeKind Kind { get; }

    public Re2Node[] Subs { get; }

    /// <summary>The code point of a <see cref="Re2NodeKind.Rune"/>.</summary>
    public int Rune { get; init; }

    public int[] Set { get; init; } = Array.Empty<int>();

    public Re2Assert Assert { get; init; }

    public int Min { get; init; }

    /// <summary>The most repetitions, or -1 for no bound.</summary>
    public int Max { get; init; }

    /// <summary>The nodes on the longest way down from this one, itself included.</summary>
    public int Height { get; }

    /// <summary>
    /// How many times the counted repetitions around the most repeated part below multiply
    /// it. Set by the parser for a <see cref="Re2NodeKind.Repeat"/>.
    /// </summary>
    public int Copies { get; init; } = 1;
}
