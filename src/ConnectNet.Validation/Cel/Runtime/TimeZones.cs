using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;

namespace ConnectNet.Validation.Cel.Runtime;

/// <summary>
/// Resolves IANA time zone names, including the legacy link names (<c>US/Central</c>,
/// <c>Japan</c>, …) that some tzdata installations no longer materialize as zone files: the
/// links are read from <c>tzdata.zi</c> when present, with a built-in table as a last resort.
/// </summary>
/// <remarks>
/// A name can come from the message being validated, so it is treated as untrusted text. Only
/// text with the form of a zone name is looked up, and only the names that resolve are kept.
/// </remarks>
internal static class TimeZones
{
    /// <summary>
    /// What an evaluation is charged for a name that has to be resolved. The platform searches
    /// its time zone data for it, which is the work of many evaluation steps, and it searches
    /// again every time for a name that does not exist.
    /// </summary>
    internal const int ResolveCost = 1000;

    /// <summary>
    /// More names than a time zone database holds. Where names are files, the form of a name
    /// already limits what resolves to the files there are; this bounds the names kept on a
    /// platform that resolves a name spelled in more than one way.
    /// </summary>
    private const int MaxResolved = 4096;

    private static readonly ConcurrentDictionary<string, TimeZoneInfo> Resolved = new(StringComparer.Ordinal);
    private static readonly Lazy<Dictionary<string, string>> Links = new(LoadLinks);

    private static readonly Dictionary<string, string> BuiltInLinks = new(StringComparer.Ordinal)
    {
        ["US/Alaska"] = "America/Anchorage",
        ["US/Aleutian"] = "America/Adak",
        ["US/Arizona"] = "America/Phoenix",
        ["US/Central"] = "America/Chicago",
        ["US/East-Indiana"] = "America/Indiana/Indianapolis",
        ["US/Eastern"] = "America/New_York",
        ["US/Hawaii"] = "Pacific/Honolulu",
        ["US/Indiana-Starke"] = "America/Indiana/Knox",
        ["US/Michigan"] = "America/Detroit",
        ["US/Mountain"] = "America/Denver",
        ["US/Pacific"] = "America/Los_Angeles",
        ["US/Samoa"] = "Pacific/Pago_Pago",
        ["Canada/Atlantic"] = "America/Halifax",
        ["Canada/Central"] = "America/Winnipeg",
        ["Canada/Eastern"] = "America/Toronto",
        ["Canada/Mountain"] = "America/Edmonton",
        ["Canada/Newfoundland"] = "America/St_Johns",
        ["Canada/Pacific"] = "America/Vancouver",
        ["GB"] = "Europe/London",
        ["Japan"] = "Asia/Tokyo",
        ["Singapore"] = "Asia/Singapore",
        ["Hongkong"] = "Asia/Hong_Kong",
        ["PRC"] = "Asia/Shanghai",
        ["ROK"] = "Asia/Seoul",
        ["NZ"] = "Pacific/Auckland",
        ["Egypt"] = "Africa/Cairo",
        ["Israel"] = "Asia/Jerusalem",
        ["Turkey"] = "Europe/Istanbul",
        ["Cuba"] = "America/Havana",
        ["Iran"] = "Asia/Tehran",
        ["Poland"] = "Europe/Warsaw",
        ["Portugal"] = "Europe/Lisbon",
        ["Eire"] = "Europe/Dublin",
        ["Iceland"] = "Atlantic/Reykjavik",
        ["Jamaica"] = "America/Jamaica",
        ["Libya"] = "Africa/Tripoli",
        ["Navajo"] = "America/Denver",
        ["Mexico/General"] = "America/Mexico_City",
        ["Brazil/East"] = "America/Sao_Paulo",
        ["Chile/Continental"] = "America/Santiago",
        ["Australia/ACT"] = "Australia/Sydney",
        ["Australia/NSW"] = "Australia/Sydney",
        ["Australia/Victoria"] = "Australia/Melbourne",
        ["Australia/Queensland"] = "Australia/Brisbane",
        ["Australia/South"] = "Australia/Adelaide",
        ["Australia/West"] = "Australia/Perth",
        ["Australia/Tasmania"] = "Australia/Hobart",
        ["Australia/North"] = "Australia/Darwin",
        ["GMT"] = "UTC",
        ["Etc/UTC"] = "UTC",
        ["Zulu"] = "UTC",
        ["UCT"] = "UTC",
    };

    /// <summary>
    /// The zone a name stands for, or null. The caller has charged the evaluation for reading
    /// the name.
    /// </summary>
    public static TimeZoneInfo? Find(EvalContext ctx, string name)
    {
        if (Resolved.TryGetValue(name, out var zone))
            return zone;
        if (!IsName(name))
            return null;

        ctx.Consume(ResolveCost);
        zone = Resolve(name);
        // A name that does not resolve is not kept: a caller can make up any number of them.
        if (zone != null && Resolved.Count < MaxResolved)
            Resolved.TryAdd(name, zone);
        return zone;
    }

    /// <summary>
    /// Whether the text has the form of a name in the time zone database: parts made of ASCII
    /// letters, digits, <c>_</c>, <c>-</c> and <c>+</c>, joined by single slashes. The platform
    /// resolves a name as a file path and keeps every name it resolves, so text such as
    /// <c>Asia//Tokyo</c> would be one more name for a zone each time it is spelled differently.
    /// </summary>
    internal static bool IsName(string name)
    {
        bool inPart = false;
        foreach (var c in name)
        {
            if (c == '/')
            {
                if (!inPart) return false;
                inPart = false;
            }
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '+')
            {
                inPart = true;
            }
            else
            {
                return false;
            }
        }
        return inPart;
    }

    private static TimeZoneInfo? Resolve(string name)
    {
        var zone = TryFind(name);
        if (zone != null) return zone;
        if (Links.Value.TryGetValue(name, out var target) || BuiltInLinks.TryGetValue(name, out target))
            return target == "UTC" ? TimeZoneInfo.Utc : TryFind(target);
        return null;
    }

    private static TimeZoneInfo? TryFind(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
            return null;
        }
        catch (InvalidTimeZoneException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> LoadLinks()
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in new[] { "/usr/share/zoneinfo/tzdata.zi", "/usr/share/lib/zoneinfo/tzdata.zi" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                foreach (var line in File.ReadLines(path))
                {
                    // Link lines: "L <target> <link-name>"
                    if (line.Length > 2 && line[0] == 'L' && line[1] == ' ')
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length == 3)
                            links[parts[2]] = parts[1];
                    }
                }
                break;
            }
            catch (IOException)
            {
                // fall back to the built-in table
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return links;
    }
}
