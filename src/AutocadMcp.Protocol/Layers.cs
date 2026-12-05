using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutocadMcp.Protocol;

/// <summary>The params of list_layers (TOOL-02): one page of the layer table, in its order.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LayerListParams : IJsonOnDeserialized
{
    /// <summary>The most layers in a page: the server's page size (SRV-06).</summary>
    public const int MaxLimit = 50;

    public required int Offset { get; init; }
    public required int Limit { get; init; }

    /// <summary>Counts the entities of model space and the layouts on each layer: a full scan.</summary>
    public required bool WithCounts { get; init; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Offset < 0)
        {
            throw new JsonException($"offset must be 0 or more (got {Offset}).");
        }

        if (Limit is < 1 or > MaxLimit)
        {
            throw new JsonException($"limit must be from 1 to {MaxLimit} (got {Limit}).");
        }
    }
}

/// <summary>The result of list_layers.</summary>
public sealed record LayerList
{
    public const string Method = "list_layers";

    /// <summary>How many layers the drawing has.</summary>
    public required int Total { get; init; }

    /// <summary>The page's layers.</summary>
    public required IReadOnlyList<LayerInfo> Layers { get; init; }
}

/// <summary>
/// One layer. The server gives it to the model as it is, so its descriptions are in the tool's
/// output schema.
/// </summary>
public sealed record LayerInfo
{
    public required string Name { get; init; }
    public required bool On { get; init; }
    public required bool Frozen { get; init; }
    public required bool Locked { get; init; }

    [Description("red, yellow, green, cyan, blue, magenta or white for colors 1 to 7, the color number for 8 to 255, or \"r,g,b\" for a true color.")]
    public required string Color { get; init; }

    public required string Linetype { get; init; }

    [Description("In millimeters. Missing if it is Default (LWDEFAULT).")]
    public double? Lineweight { get; init; }

    public required bool Plottable { get; init; }

    [Description("True for the current layer, where new entities go.")]
    public required bool Current { get; init; }

    [Description("How many entities of model space and the layouts are on it. Only with withCounts.")]
    public int? Entities { get; init; }
}
