using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The list_layers method (TOOL-02): one page of the layer table, in its order, so that a layer
/// added between two pages comes last. Reads only, in one step.
/// </summary>
internal static class ListLayers
{
    public static Handler<LayerListParams, Document> Create() =>
        (parameters, context) =>
        {
            var database = context.Drawing.Database;
            using var transaction = database.TransactionManager.StartOpenCloseTransaction();
            var ids = ((LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead)).Cast<ObjectId>().ToList();
            var counts = parameters.WithCounts ? CountEntities(database, transaction) : null;
            var list = new LayerList
            {
                Total = ids.Count,
                Layers =
                [
                    .. ids.Skip(parameters.Offset).Take(parameters.Limit).Select(id =>
                    {
                        var layer = (LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead);
                        var color = layer.Color;
                        return new LayerInfo
                        {
                            Name = layer.Name,
                            On = !layer.IsOff,
                            Frozen = layer.IsFrozen,
                            Locked = layer.IsLocked,
                            Color = LayerFormat.Color(
                                color.ColorMethod == ColorMethod.ByAci ? color.ColorIndex : null, color.Red, color.Green, color.Blue),
                            Linetype = ((LinetypeTableRecord)transaction.GetObject(layer.LinetypeObjectId, OpenMode.ForRead)).Name,
                            Lineweight = LayerFormat.Lineweight((int)layer.LineWeight),
                            Plottable = layer.IsPlottable,
                            Current = id == database.Clayer,
                            Entities = counts?.GetValueOrDefault(id),
                        };
                    }),
                ],
            };
            return new Response
            {
                Id = context.RequestId,
                Result = JsonSerializer.SerializeToElement(list, ProtocolJsonContext.Default.LayerList),
            };
        };

    // ponytail: one step, so AutoCAD waits for the whole scan. Use the batch runner's slices if
    // large drawings make AutoCAD freeze.
    private static Dictionary<ObjectId, int> CountEntities(Database database, Transaction transaction)
    {
        var counts = new Dictionary<ObjectId, int>();
        foreach (ObjectId blockId in (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead))
        {
            var block = (BlockTableRecord)transaction.GetObject(blockId, OpenMode.ForRead);
            if (!block.IsLayout)
            {
                continue;
            }

            foreach (ObjectId id in block)
            {
                var layer = ((Entity)transaction.GetObject(id, OpenMode.ForRead)).LayerId;
                counts[layer] = counts.GetValueOrDefault(layer) + 1;
            }
        }

        return counts;
    }
}
