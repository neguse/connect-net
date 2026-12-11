using System;

namespace ConnectNet.Validation.Cel.Runtime;

/// <summary>
/// Finds one sequence inside another in time linear in the two lengths, whatever they hold
/// (Knuth-Morris-Pratt). The framework's search is faster on ordinary text and takes time
/// proportional to the product of the lengths on text built against it, and here both
/// sequences can come from the validated message.
/// </summary>
internal sealed class LinearSearch<T> where T : IEquatable<T>
{
    private readonly ReadOnlyMemory<T> _sought;

    // _fallback[i]: of the first i + 1 sought elements, how many at the end repeat the start.
    private readonly int[] _fallback;

    public LinearSearch(ReadOnlyMemory<T> sought)
    {
        _sought = sought;
        var s = sought.Span;
        _fallback = new int[s.Length];
        for (int i = 1, matched = 0; i < s.Length; i++)
        {
            while (matched > 0 && !s[i].Equals(s[matched])) matched = _fallback[matched - 1];
            if (s[i].Equals(s[matched])) matched++;
            _fallback[i] = matched;
        }
    }

    /// <summary>The first index at or after <paramref name="start"/> where the sought sequence begins, or -1.</summary>
    public int IndexIn(ReadOnlySpan<T> text, int start)
    {
        var s = _sought.Span;
        if (s.Length == 0)
            return start <= text.Length ? start : -1;
        for (int i = start, matched = 0; i < text.Length; i++)
        {
            while (matched > 0 && !text[i].Equals(s[matched])) matched = _fallback[matched - 1];
            if (text[i].Equals(s[matched])) matched++;
            if (matched == s.Length) return i - matched + 1;
        }
        return -1;
    }
}
