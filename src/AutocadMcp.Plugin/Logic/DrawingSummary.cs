using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>The parts of get_drawing_info that don't need AutoCAD.</summary>
internal static class DrawingSummary
{
    // The INSUNITS codes 0 to 24, in order, as AutoCAD's documentation lists them.
    private static readonly string[] UnitNames =
    [
        "unitless", "inches", "feet", "miles", "millimeters", "centimeters", "meters", "kilometers",
        "microinches", "mils", "yards", "angstroms", "nanometers", "microns", "decimeters", "decameters",
        "hectometers", "gigameters", "astronomical units", "light years", "parsecs",
        "US survey feet", "US survey inches", "US survey yards", "US survey miles",
    ];

    /// <summary>The name of an INSUNITS code, or "unknown".</summary>
    public static string UnitsName(int code) => code >= 0 && code < UnitNames.Length ? UnitNames[code] : "unknown";

    /// <summary>Counts the types, and returns the most common first, then by name.</summary>
    /// <param name="types">One per entity.</param>
    /// <param name="limit">How many types to return at most.</param>
    public static (int Total, IReadOnlyList<EntityTypeCount> MostCommon) CountTypes(IEnumerable<string> types, int limit)
    {
        var counts = types
            .GroupBy(type => type, StringComparer.Ordinal)
            .Select(group => new EntityTypeCount { Type = group.Key, Count = group.Count() })
            .ToList();
        return (
            counts.Sum(count => count.Count),
            [.. counts.OrderByDescending(count => count.Count).ThenBy(count => count.Type, StringComparer.Ordinal).Take(limit)]);
    }
}
