using System;
using System.Collections.Generic;
using System.Text;

namespace ConnectNet.Validation.Internal.Re2;

/// <summary>The sets <c>\p{name}</c> names: Unicode general categories and scripts.</summary>
internal static class Re2Unicode
{
    private static readonly Dictionary<string, (int[] Set, bool Negated)> Tables = Build();

    /// <summary>
    /// The set of a name. <paramref name="negated"/> says the name means every code point
    /// outside the set.
    /// </summary>
    public static bool TryGet(string name, out int[] set, out bool negated)
    {
        var found = Tables.TryGetValue(Canonical(name), out var table);
        (set, negated) = table;
        return found;
    }

    // A name is looked up without regard to case, spaces, hyphens and underscores. A name
    // written the way a category or a script is listed is that one first; any other
    // spelling is an alias of a category before it is a script.
    private static Dictionary<string, (int[] Set, bool Negated)> Build()
    {
        var categories = Load(Re2UnicodeData.Categories);
        var scripts = Load(Re2UnicodeData.Scripts);
        var tables = new Dictionary<string, (int[] Set, bool Negated)>(StringComparer.Ordinal)
        {
            ["Any"] = (Re2CharSet.Any, false),
            ["Assigned"] = (categories["Cn"], true),
            ["Ascii"] = (new[] { 0, 0x7F }, false),
            ["Lc"] = (categories["LC"], false),
        };
        foreach (var (name, set) in categories)
        {
            if (Canonical(name) == name)
                tables.TryAdd(name, (set, false));
        }
        foreach (var (name, set) in scripts)
        {
            if (Canonical(name) == name)
                tables.TryAdd(name, (set, false));
        }
        foreach (var (alias, category) in Re2UnicodeData.CategoryAliases)
            tables.TryAdd(Canonical(alias), (categories[category], false));
        foreach (var (name, set) in scripts)
            tables.TryAdd(Canonical(name), (set, false));
        return tables;
    }

    private static Dictionary<string, int[]> Load((string Name, int Start, int Length)[] index)
    {
        var sets = new Dictionary<string, int[]>(StringComparer.Ordinal);
        foreach (var (name, start, length) in index)
            sets[name] = Re2UnicodeData.Ranges.Slice(start, length).ToArray();
        return sets;
    }

    // The first letter in upper case, the others in lower case, and no space, hyphen or
    // underscore.
    private static string Canonical(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is '_' or '-' or ' ')
                continue;
            if (text.Length == 0)
                text.Append(c is >= 'a' and <= 'z' ? (char)(c - 'a' + 'A') : c);
            else
                text.Append(c is >= 'A' and <= 'Z' ? (char)(c - 'A' + 'a') : c);
        }
        return text.ToString();
    }
}
