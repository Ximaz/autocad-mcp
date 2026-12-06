using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using AutocadMcp.Protocol;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>Tools about entities.</summary>
internal static class EntityTools
{
    /// <summary>The most types, and layers, in the counts of query_entities.</summary>
    public const int MaxCounts = 20;

    [McpServerTool(
        Name = "create_entities", Title = "Create entities", ReadOnly = false, Destructive = false, Idempotent = false,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Creates lines, circles, arcs, lightweight polylines, texts, mtexts and block inserts in this conversation's "
        + "drawing, up to 100,000 in one call. Each item has the fields that get_entities gives for its type. "
        + "Each item is created or fails on its own, and the result gives the new entities' handles.")]
    public static async Task<BatchSummary> CreateEntities(
        RequestContext<CallToolRequestParams> call,
        [Description("The entities, created in this order.")]
        [MinLength(1)]
        [MaxLength(EntityCreation.MaxItems)]
        IReadOnlyList<NewEntity> items,
        IProgress<ProgressNotificationValue> progress,
        [Description("A layout's name, to draw on its sheet. Model space if missing.")]
        [MaxLength(255)]
        string? space = null,
        [Description("Creates the missing layers, white and Continuous, instead of failing their items.")]
        bool createMissingLayers = false,
        CancellationToken cancellationToken = default)
    {
        Check(items, item => item.Problem());
        return Results.Summarize(await Autocad.RunBatchAsync(
            call,
            EntityCreation.Method,
            items,
            chunk => JsonSerializer.SerializeToElement(
                new EntityCreation { Items = chunk, Space = space, CreateMissingLayers = createMissingLayers },
                ProtocolJsonContext.Default.EntityCreation),
            progress,
            cancellationToken));
    }

    [McpServerTool(
        Name = "delete_entities", Title = "Delete entities", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Deletes entities of this conversation's drawing: by handle, up to 100,000 in one call, or all those that "
        + "match query_entities' filters, only if they are exactly expectedCount. Each entity is deleted or fails "
        + "on its own. Entities on locked layers aren't deleted.")]
    public static async Task<BatchSummary> DeleteEntities(
        RequestContext<CallToolRequestParams> call,
        IProgress<ProgressNotificationValue> progress,
        [Description("The entities' handles. Or else give filters, like query_entities', with expectedCount.")]
        [MinLength(1)]
        [MaxLength(EntityDeletion.MaxItems)]
        string[]? handles = null,
        [MinLength(1)]
        string[]? types = null,
        [MinLength(1)]
        string[]? layers = null,
        [MaxLength(255)]
        string? block = null,
        EntityWindow? window = null,
        [MaxLength(255)]
        string? space = null,
        [Description("With filters: how many entities query_entities found with them. If they don't match exactly that many now, nothing is deleted.")]
        [Range(1, EntityDeletion.MaxItems)]
        int? expectedCount = null,
        CancellationToken cancellationToken = default)
    {
        var filtered = types is not null || layers is not null || block is not null || window is not null || space is not null;
        if (handles is not null && (filtered || expectedCount is not null))
        {
            throw new ToolException(ToolErrors.ValidationFailed, "Give handles, or filters with expectedCount, not both.");
        }

        if (handles is null && expectedCount is null)
        {
            throw new ToolException(
                ToolErrors.ValidationFailed, "Give handles, or filters with expectedCount: how many entities query_entities found with them.");
        }

        if (handles is not null)
        {
            Check(handles, EntityHandle.Problem, "handles");
        }
        else
        {
            // ponytail: this request has its own time limit, so the call can take a little more than
            // AUTOCAD_MCP_TIMEOUT (SRV-07). Share the limit if it matters.
            var match = new EntityMatch
            {
                Types = types,
                Layers = layers,
                Block = block,
                Window = window,
                Space = space,
                ExpectedCount = expectedCount!.Value,
            };
            var result = await Autocad.RunAsync(
                call,
                EntityMatch.Method,
                JsonSerializer.SerializeToElement(match, ProtocolJsonContext.Default.EntityMatch),
                cancellationToken);
            handles = [.. (result.Deserialize(ProtocolJsonContext.Default.EntityHandles)
                ?? throw new InvalidOperationException("The plugin's result is null.")).Handles];
        }

        return Results.Summarize(await Autocad.RunBatchAsync(
            call,
            EntityDeletion.Method,
            handles,
            chunk => JsonSerializer.SerializeToElement(new EntityDeletion { Handles = chunk }, ProtocolJsonContext.Default.EntityDeletion),
            progress,
            cancellationToken));
    }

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
        Name = "modify_entities", Title = "Modify entities", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Changes entities of this conversation's drawing by handle, up to 100,000 in one call: layer, color, "
        + "linetype, lineweight, text content, attribute values, and one move, rotation or scaling per item. "
        + "Each item is done or fails on its own. Entities on locked layers aren't changed.")]
    public static async Task<BatchSummary> ModifyEntities(
        RequestContext<CallToolRequestParams> call,
        [Description("The changes, done in this order. Several items can change the same entity.")]
        [MinLength(1)]
        [MaxLength(EntityChanges.MaxItems)]
        IReadOnlyList<EntityChange> items,
        IProgress<ProgressNotificationValue> progress,
        CancellationToken cancellationToken = default)
    {
        Check(items, item => item.Problem());
        return Results.Summarize(await Autocad.RunBatchAsync(
            call,
            EntityChanges.Method,
            items,
            chunk => JsonSerializer.SerializeToElement(new EntityChanges { Items = chunk }, ProtocolJsonContext.Default.EntityChanges),
            progress,
            cancellationToken));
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

    // Before AutoCAD, so that nothing is done if one item is wrong, and the message gives its position in the call.
    private static void Check<T>(IReadOnlyList<T> items, Func<T, string?> problem, string name = "items")
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (problem(items[i]) is { } text)
            {
                throw new ToolException(ToolErrors.ValidationFailed, $"{name}[{i}]: {text}");
            }
        }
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
