using System;
using System.Collections.Generic;

namespace ConnectNet.Validation.Internal.Re2;

/// <summary>
/// Simple case folding, which is what <c>(?i)</c> means in RE2: the code points that fold
/// to one another form an orbit, such as <c>k</c>, <c>K</c> and the Kelvin sign.
/// </summary>
internal static class Re2Fold
{
    /// <summary>
    /// The next code point of the orbit: the smallest above this one, or the smallest of
    /// all after the largest. A code point alone in its orbit is its own next.
    /// </summary>
    public static int Next(int codePoint)
    {
        var index = Re2UnicodeData.FoldFrom.BinarySearch(codePoint);
        return index < 0 ? codePoint : Re2UnicodeData.FoldTo[index];
    }

    /// <summary>Adds, for every code point of the set, the others of its orbit.</summary>
    public static void AddOrbits(int[] set, List<int> ranges)
    {
        var from = Re2UnicodeData.FoldFrom;
        for (var k = 0; k < set.Length; k += 2)
        {
            var index = from.BinarySearch(set[k]);
            if (index < 0)
                index = ~index;
            for (; index < from.Length && from[index] <= set[k + 1]; index++)
            {
                for (var other = Next(from[index]); other != from[index]; other = Next(other))
                {
                    ranges.Add(other);
                    ranges.Add(other);
                }
            }
        }
    }
}
