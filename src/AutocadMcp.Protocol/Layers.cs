using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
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

/// <summary>The params of manage_layers (TOOL-03): a batch of changes, done one by one (PLG-04).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LayerChanges
{
    public const string Method = "manage_layers";

    public required IReadOnlyList<LayerChange> Items { get; init; }
}

/// <summary>
/// One item of manage_layers. The server's tool takes it as it is, so its descriptions are in the
/// tool's input schema.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LayerChange
{
    [JsonConverter(typeof(LayerActionConverter))]
    public required LayerAction Action { get; init; }

    [Description("The layer to create, update or delete.")]
    [MaxLength(255)]
    public required string Name { get; init; }

    [Description("Only with update: renames the layer.")]
    [MaxLength(255)]
    public string? NewName { get; init; }

    [Description("red, yellow, green, cyan, blue, magenta, white, a color number from 1 to 255, or \"r,g,b\" for a true color. White if missing on create.")]
    [MaxLength(20)]
    public string? Color { get; init; }

    [Description("A linetype already loaded in the drawing. Continuous if missing on create.")]
    [MaxLength(255)]
    public string? Linetype { get; init; }

    [Description("In millimeters: 0, 0.05, 0.09, 0.13, 0.15, 0.18, 0.2, 0.25, 0.3, 0.35, 0.4, 0.5, 0.53, 0.6, 0.7, 0.8, 0.9, 1, 1.06, 1.2, 1.4, 1.58, 2 or 2.11. Default if missing on create.")]
    [Range(0, 2.11)]
    public double? Lineweight { get; init; }

    [Description("True if missing on create.")]
    public bool? On { get; init; }

    [Description("False if missing on create. The current layer can't be frozen.")]
    public bool? Frozen { get; init; }

    [Description("False if missing on create.")]
    public bool? Locked { get; init; }

    [Description("True if missing on create.")]
    public bool? Plottable { get; init; }
}

/// <summary>Written in lower case in JSON, like "create".</summary>
public enum LayerAction
{
    Create,
    Update,
    Delete,
}

/// <summary>
/// On the property, because it comes before the options' converters: the MCP SDK's would write
/// Create, not create.
/// </summary>
public sealed class LayerActionConverter()
    : JsonStringEnumConverter<LayerAction>(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false);
