using System;

namespace ConnectNet.Validation.Internal.Re2;

/// <summary>A pattern that is not RE2, or is more than <see cref="Re2Cost.Max"/> to compile.</summary>
internal sealed class Re2SyntaxException : Exception
{
    public Re2SyntaxException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// What compiling one pattern has taken: the nodes it parsed to, the ranges of the sets it
/// built and the instructions written for it. The size of the program is within it.
/// </summary>
internal sealed class Re2Cost
{
    public const int Max = 1_000_000;

    public int Total { get; private set; }

    public void Add(int amount)
    {
        Total += amount;
        if (Total > Max)
            throw new Re2SyntaxException("the pattern is too large");
    }
}
