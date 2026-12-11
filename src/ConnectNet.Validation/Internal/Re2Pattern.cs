using System.Collections.Concurrent;
using ConnectNet.Validation.Internal.Re2;

namespace ConnectNet.Validation.Internal;

/// <summary>
/// The compiled form of a buf.validate <c>string.pattern</c> / <c>bytes.pattern</c> and of
/// the pattern of CEL's <c>matches()</c>, which the specifications define as RE2. A pattern
/// is read and matched by this library's own RE2 (<see cref="Re2Program"/>), so that what a
/// schema accepts is what protovalidate-go accepts for the same .proto, and so that a match
/// is bounded by the work it does and not by a clock.
/// </summary>
internal static class Re2Pattern
{
    /// <summary>A pattern as the cache keeps it: its program, or why it has none.</summary>
    internal sealed class Compiled
    {
        public Compiled(Re2Program? program, string? error, int weight)
        {
            Program = program;
            Error = error;
            Weight = weight;
        }

        public Re2Program? Program { get; }

        public string? Error { get; }

        /// <summary>
        /// What the cache counts for it: the length of the pattern and, with a program, what
        /// compiling took, which is not less than the size of the program.
        /// </summary>
        public int Weight { get; }
    }

    // Caches compilation outcomes, failures included, so an invalid pattern is discovered once
    // instead of read again for every value it is evaluated against. Patterns come from
    // .proto definitions, but descriptors can be loaded at runtime (per-tenant schemas), and a
    // rule can take its pattern from the message it validates, so the cache is bounded in the
    // number of patterns and in their weight. When a pattern does not fit, the cache is
    // emptied and starts again: the patterns in use come back with their next use, and the
    // others do not stay to keep them out.
    private const int MaxCacheEntries = 1024;
    private const int MaxCachedWeight = 1 << 20;
    private static readonly ConcurrentDictionary<string, Compiled> Cache = new();
    private static readonly object CacheLock = new();
    private static int s_cachedWeight;

    /// <summary>
    /// Returns the compiled form of an RE2 pattern. <paramref name="cost"/> is what compiling
    /// took when this call had to compile, and nothing when the pattern was kept.
    /// </summary>
    public static Compiled Get(string pattern, out int cost)
    {
        cost = 0;
        if (Cache.TryGetValue(pattern, out var kept))
            return kept;
        var program = Re2Program.Compile(pattern, out var error, out cost);
        return Keep(pattern, new Compiled(program, error, pattern.Length + (program == null ? 0 : cost)));
    }

    /// <summary>The number of patterns kept, and their weight.</summary>
    internal static (int Patterns, int Weight) Cached
    {
        get
        {
            lock (CacheLock)
                return (Cache.Count, s_cachedWeight);
        }
    }

    /// <summary>
    /// Puts a compiled pattern in the cache and returns the entry now there for it. A pattern
    /// heavier than the cache holds is not kept.
    /// </summary>
    private static Compiled Keep(string pattern, Compiled compiled)
    {
        if (compiled.Weight > MaxCachedWeight)
            return compiled;

        lock (CacheLock)
        {
            if (Cache.TryGetValue(pattern, out var existing))
                return existing;
            if (Cache.Count >= MaxCacheEntries || s_cachedWeight + compiled.Weight > MaxCachedWeight)
            {
                Cache.Clear();
                s_cachedWeight = 0;
            }
            Cache[pattern] = compiled;
            s_cachedWeight += compiled.Weight;
            return compiled;
        }
    }
}
