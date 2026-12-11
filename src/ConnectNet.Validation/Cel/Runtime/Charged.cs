using System;

namespace ConnectNet.Validation.Cel.Runtime;

/// <summary>Comparisons of text and bytes that charge the budget for what they read.</summary>
internal static class Charged
{
    /// <summary>
    /// Whether two spans hold the same items. Spans of one length are read as far as they are
    /// the same, and that much is charged.
    /// </summary>
    public static bool Equal<T>(ReadOnlySpan<T> x, ReadOnlySpan<T> y, EvalBudget budget) where T : IEquatable<T>
    {
        if (x.Length != y.Length) return false;
        var shared = x.CommonPrefixLength(y);
        budget.Consume(shared);
        return shared == x.Length;
    }
}
