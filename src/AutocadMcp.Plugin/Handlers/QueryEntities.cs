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
            var layerTable = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
            var blockTable = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
            var layouts = (DBDictionary)transaction.GetObject(database.LayoutDictionaryId, OpenMode.ForRead);

            // A name that doesn't exist is an error, not 0 entities: it is more likely a mistake.
            string? missing = null;
            if (query.Space is { } layout && !layout.Equals(ModelSpace, StringComparison.OrdinalIgnoreCase) && !layouts.Contains(layout))
            {
                missing = $"No layout is named {layout}. Use {string.Join(", ", layouts.Cast<DBDictionaryEntry>().Select(entry => entry.Key).Take(20))}.";
            }
            else if (query.Layers?.FirstOrDefault(name => !layerTable.Has(name)) is { } layer)
            {
                missing = $"No layer is named {layer}.";
            }
            else if (query.Block is { } block && !blockTable.Has(block))
            {
                missing = $"No block is named {block}.";
            }

            if (missing is not null)
            {
                return Response.Failure(context.RequestId, ErrorCode.NotFound, missing);
            }

            var space = query.Space is null || query.Space.Equals(ModelSpace, StringComparison.OrdinalIgnoreCase)
                ? SymbolUtilityServices.GetBlockModelSpaceId(database)
                : ((Layout)transaction.GetObject(layouts.GetAt(query.Space), OpenMode.ForRead)).BlockTableRecordId;
            var types = query.Types is { } names ? new HashSet<string>(names, StringComparer.OrdinalIgnoreCase) : null;
            var layers = query.Layers?.Select(name => layerTable[name]).ToHashSet();
            var blockId = query.Block is { } blockName ? blockTable[blockName] : (ObjectId?)null;
            var layerNames = layerTable.Cast<ObjectId>()
                .ToDictionary(id => id, id => ((LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead)).Name);

            var total = 0;
            var byType = new Dictionary<string, int>();
            var byLayer = new Dictionary<ObjectId, int>();
            var rows = new List<EntityRow>();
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
                    || (query.Window is { } window && !(entity.Bounds is { } bounds && EntityWindowTest.Contains(
                        window, bounds.MinPoint.X, bounds.MinPoint.Y, bounds.MaxPoint.X, bounds.MaxPoint.Y))))
                {
                    continue;
                }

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
}
