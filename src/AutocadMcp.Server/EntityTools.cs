using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using AutocadMcp.Protocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>Tools about entities.</summary>
internal static class EntityTools
{
    /// <summary>The most types, and layers, in the counts of query_entities.</summary>
    public const int MaxCounts = 20;

    /// <summary>The most handles in a call of get_entities.</summary>
    public const int MaxHandles = 200;

    [McpServerTool(
        Name = "get_entities", Title = "Get entities", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Gives the details of entities of this conversation's drawing, by handle, a page at a time: type, layer, "
        + "color, linetype, lineweight, and the geometry of lines, circles, arcs, lightweight polylines, texts, "
        + "mtexts and inserts.")]
    public static async Task<Page<EntityDetails>> GetEntities(
        RequestContext<CallToolRequestParams> call,
        [Description("The entities' handles, like those that query_entities gives.")]
        [MinLength(1)]
        [MaxLength(MaxHandles)]
        string[] handles,
        [Description("The first handle to give, from 0.")]
        [Range(0, int.MaxValue)]
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        // Here, so that the message gives the handle's position in the call, not in the page.
        for (var i = 0; i < handles.Length; i++)
        {
            if (!EntityHandle.TryParse(handles[i], out _))
            {
                throw new ToolException(ToolErrors.ValidationFailed, EntityDetailsQuery.NotAHandle(i, handles[i]));
            }
        }

        var asked = handles.Skip(offset).Take(EntityDetailsQuery.MaxHandles).ToArray();
        IReadOnlyList<EntityDetails> rows = [];
        if (asked.Length > 0)
        {
            var result = await Autocad.RunAsync(
                call,
                EntityDetailsQuery.Method,
                JsonSerializer.SerializeToElement(new EntityDetailsQuery { Handles = asked }, ProtocolJsonContext.Default.EntityDetailsQuery),
                cancellationToken);
            rows = (result.Deserialize(ProtocolJsonContext.Default.EntityDetailsList)
                ?? throw new InvalidOperationException("The plugin's result is null.")).Entities;
        }

        return Results.Page(rows, offset, handles.Length);
    }

    [McpServerTool(
        Name = "query_entities", Title = "Query entities", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Finds the entities of this conversation's drawing that match every filter given, in one space: how many "
        + "of each type and on each layer, and a page of them (handle, type, layer). Without filters, it gives "
        + "everything in model space.")]
    public static async Task<EntityPage> QueryEntities(
        RequestContext<CallToolRequestParams> call,
        [Description("Only these types, by DXF name: LINE, LWPOLYLINE, CIRCLE, ARC, TEXT, MTEXT, INSERT...")]
        [MinLength(1)]
        string[]? types = null,
        [Description("Only on these layers.")]
        [MinLength(1)]
        string[]? layers = null,
        [Description("Only inserts of this block, even a dynamic one.")]
        [MaxLength(255)]
        string? block = null,
        [Description("Only in this rectangle, in the space's coordinates.")]
        EntityWindow? window = null,
        [Description("Model (the default), or a layout's name.")]
        [MaxLength(255)]
        string? space = null,
        [Description("The first entity to give, from 0.")]
        [Range(0, int.MaxValue)]
        int offset = 0,
        [Description("The most entities to give. A page may have fewer, to stay short.")]
        [Range(1, EntityQuery.MaxLimit)]
        int limit = EntityQuery.MaxLimit,
        CancellationToken cancellationToken = default)
    {
        var query = new EntityQuery
        {
            Types = types,
            Layers = layers,
            Block = block,
            Window = window,
            Space = space,
            Offset = offset,
            Limit = limit,
        };
        var result = await Autocad.RunAsync(
            call,
            EntityQuery.Method,
            JsonSerializer.SerializeToElement(query, ProtocolJsonContext.Default.EntityQuery),
            cancellationToken);
        var list = result.Deserialize(ProtocolJsonContext.Default.EntityList)
            ?? throw new InvalidOperationException("The plugin's result is null.");
        List<string> notes = [];
        if (list.ByType.Count > MaxCounts)
        {
            notes.Add(Invariant($"byType has only the {MaxCounts} largest of {list.ByType.Count} types: filter by types to count the others."));
        }

        if (list.ByLayer.Count > MaxCounts)
        {
            notes.Add(Invariant($"byLayer has only the {MaxCounts} largest of {list.ByLayer.Count} layers: filter by layers to count the others."));
        }

        var byType = Largest(list.ByType);
        var byLayer = Largest(list.ByLayer);
        return Results.Page(list.Entities, offset, list.Total, page => new EntityPage
        {
            Total = page.Total,
            ByType = byType,
            ByLayer = byLayer,
            Returned = page.Returned,
            NextOffset = page.NextOffset,
            Note = string.Join(" ", notes.Append(page.Note).OfType<string>()) is { Length: > 0 } note ? note : null,
            Rows = page.Rows,
        });
    }

    private static Dictionary<string, int> Largest(IReadOnlyDictionary<string, int> counts) =>
        counts.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(MaxCounts).ToDictionary();

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The result of query_entities: the counts, then one page (SRV-06).</summary>
internal sealed record EntityPage
{
    public required int Total { get; init; }

    [Description("How many of them have each type, the most first.")]
    public required IReadOnlyDictionary<string, int> ByType { get; init; }

    [Description("How many of them are on each layer, the most first.")]
    public required IReadOnlyDictionary<string, int> ByLayer { get; init; }

    public required int Returned { get; init; }

    [Description("Where the next page starts. Absent on the last page.")]
    public int? NextOffset { get; init; }

    public string? Note { get; init; }
    public required IReadOnlyList<EntityRow> Rows { get; init; }
}
