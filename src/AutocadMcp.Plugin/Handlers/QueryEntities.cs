using System.Globalization;
using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The query_entities method (TOOL-04): counts the entities of one space that match the filters,
/// by type and by layer, and gives one page of them, in the space's order. Reads only, in one step.
/// </summary>
internal static class QueryEntities
{
    private const string ModelSpace = "Model";

    // ponytail: one step, so AutoCAD waits for the whole scan (TOOL-04 allows 2 s for 100,000
    // entities). Use the batch runner's slices if large drawings make AutoCAD freeze.
    public static Handler<EntityQuery, Document> Create() =>
        (query, context) =>
        {
            var database = context.Drawing.Database;
            using var transaction = database.TransactionManager.StartOpenCloseTransaction();
            if (Missing(query, database, transaction) is { } missing)
            {
                return Response.Failure(context.RequestId, ErrorCode.NotFound, missing);
            }

            var layerTable = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
            var layerNames = layerTable.Cast<ObjectId>()
                .ToDictionary(id => id, id => ((LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead)).Name);

            var total = 0;
            var byType = new Dictionary<string, int>();
            var byLayer = new Dictionary<ObjectId, int>();
            var rows = new List<EntityRow>();
            foreach (var (id, type, entity) in Matches(query, database, transaction))
            {
                total++;
                byType[type] = byType.GetValueOrDefault(type) + 1;
                byLayer[entity.LayerId] = byLayer.GetValueOrDefault(entity.LayerId) + 1;
                if (total > query.Offset && rows.Count < query.Limit)
                {
                    rows.Add(new EntityRow { Handle = id.Handle.ToString(CultureInfo.InvariantCulture), Type = type, Layer = layerNames[entity.LayerId] });
                }
            }

            var list = new EntityList
            {
                Total = total,
                ByType = byType,
                ByLayer = byLayer.ToDictionary(pair => layerNames[pair.Key], pair => pair.Value),
                Entities = rows,
            };
            return new Response
            {
                Id = context.RequestId,
                Result = JsonSerializer.SerializeToElement(list, ProtocolJsonContext.Default.EntityList),
            };
        };

    /// <summary>
    /// The message of <see cref="ErrorCode.NotFound"/> if the filters name a layout, layer or block
    /// that the drawing doesn't have, or null. A name that doesn't exist is an error, not 0
    /// entities: it is more likely a mistake.
    /// </summary>
    public static string? Missing(EntityFilter filter, Database database, Transaction transaction)
    {
        var layerTable = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
        var blockTable = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
        var layouts = (DBDictionary)transaction.GetObject(database.LayoutDictionaryId, OpenMode.ForRead);
        return filter.Space is { } layout && !layout.Equals(ModelSpace, StringComparison.OrdinalIgnoreCase) && !layouts.Contains(layout)
                ? $"No layout is named {layout}. Use {string.Join(", ", layouts.Cast<DBDictionaryEntry>().Select(entry => entry.Key).Take(20))}."
            : filter.Layers?.FirstOrDefault(name => !layerTable.Has(name)) is { } layer ? $"No layer is named {layer}."
            : filter.Block is { } block && !blockTable.Has(block) ? $"No block is named {block}."
            : null;
    }

    /// <summary>The entities that match the filters, in the space's order. <see cref="Missing"/> must have found nothing.</summary>
    public static IEnumerable<(ObjectId Id, string Type, Entity Entity)> Matches(EntityFilter filter, Database database, Transaction transaction)
    {
        var layerTable = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
        var blockTable = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
        var layouts = (DBDictionary)transaction.GetObject(database.LayoutDictionaryId, OpenMode.ForRead);
        var space = filter.Space is null || filter.Space.Equals(ModelSpace, StringComparison.OrdinalIgnoreCase)
            ? SymbolUtilityServices.GetBlockModelSpaceId(database)
            : ((Layout)transaction.GetObject(layouts.GetAt(filter.Space), OpenMode.ForRead)).BlockTableRecordId;
        var types = filter.Types is { } names ? new HashSet<string>(names, StringComparer.OrdinalIgnoreCase) : null;
        var layers = filter.Layers?.Select(name => layerTable[name]).ToHashSet();
        var blockId = filter.Block is { } blockName ? blockTable[blockName] : (ObjectId?)null;
        foreach (ObjectId id in (BlockTableRecord)transaction.GetObject(space, OpenMode.ForRead))
        {
            // The type needs no opening, so it is checked first.
            var type = id.ObjectClass.DxfName;
            if ((types is not null && !types.Contains(type)) || (blockId is not null && type != "INSERT"))
            {
                continue;
            }

            var entity = (Entity)transaction.GetObject(id, OpenMode.ForRead);
            if ((layers is not null && !layers.Contains(entity.LayerId))
                || (blockId is { } wanted && !(entity is BlockReference insert && insert.DynamicBlockTableRecord == wanted))
                || (filter.Window is { } window && !(entity.Bounds is { } bounds && EntityWindowTest.Contains(
                    window, bounds.MinPoint.X, bounds.MinPoint.Y, bounds.MaxPoint.X, bounds.MaxPoint.Y))))
            {
                continue;
            }

            yield return (id, type, entity);
        }
    }
}
