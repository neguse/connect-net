using System;
using System.Collections.Generic;

namespace ConnectNet.Validation.Internal.Re2;

/// <summary>
/// Sets of code points. A set is its ranges: the first and the last code point of each, in
/// order, with at least one code point between one range and the next.
/// </summary>
internal static class Re2CharSet
{
    public const int MaxCodePoint = 0x10FFFF;

    public static readonly int[] Any = { 0, MaxCodePoint };

    public static bool Contains(int[] set, int codePoint)
    {
        int low = 0, high = set.Length / 2 - 1;
        while (low <= high)
        {
            var middle = (low + high) >> 1;
            if (codePoint < set[2 * middle])
                high = middle - 1;
            else if (codePoint > set[2 * middle + 1])
                low = middle + 1;
            else
                return true;
        }
        return false;
    }

    /// <summary>The set of ranges given in any order, apart or not.</summary>
    public static int[] Of(List<int> ranges)
    {
        var keys = new long[ranges.Count / 2];
        for (var i = 0; i < keys.Length; i++)
            keys[i] = ((long)ranges[2 * i] << 32) | (uint)ranges[2 * i + 1];
        Array.Sort(keys);

        var set = new int[ranges.Count];
        var length = 0;
        foreach (var key in keys)
        {
            int first = (int)(key >> 32), last = (int)key;
            if (length > 0 && first <= set[length - 1] + 1)
            {
                if (last > set[length - 1])
                    set[length - 1] = last;
            }
            else
            {
                set[length++] = first;
                set[length++] = last;
            }
        }
        Array.Resize(ref set, length);
        return set;
    }

    /// <summary>Every code point the set does not hold.</summary>
    public static int[] Not(int[] set)
    {
        var ranges = new List<int>(set.Length + 2);
        var next = 0;
        for (var i = 0; i < set.Length; i += 2)
        {
            if (set[i] > next)
            {
                ranges.Add(next);
                ranges.Add(set[i] - 1);
            }
            next = set[i + 1] + 1;
        }
        if (next <= MaxCodePoint)
        {
            ranges.Add(next);
            ranges.Add(MaxCodePoint);
        }
        return ranges.ToArray();
    }
}
