using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The list_blocks method (TOOL-09): one page of the block table, in its order, so that a block
/// added between two pages comes last. Reads only, in one step.
/// </summary>
internal static class ListBlocks
{
    public static Handler<BlockListParams, Document> Create() =>
        (parameters, context) =>
        {
            var database = context.Drawing.Database;
            using var transaction = database.TransactionManager.StartOpenCloseTransaction();

            // A layout's block isn't one to insert: create_entities refuses it.
            List<BlockTableRecord> blocks =
            [
                .. ((BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead)).Cast<ObjectId>()
                    .Select(id => (BlockTableRecord)transaction.GetObject(id, OpenMode.ForRead))
                    .Where(block => !block.IsLayout && (parameters.IncludeAnonymous || !block.IsAnonymous)),
            ];
            var counts = parameters.WithReferenceCounts ? CountInserts(database, transaction) : null;
            var list = new BlockList
            {
                Total = blocks.Count,
                Blocks =
                [
                    .. blocks.Skip(parameters.Offset).Take(parameters.Limit).Select(block => new BlockInfo
                    {
                        Name = block.Name,
                        Entities = block.Cast<ObjectId>().Count(),
                        BasePoint = [block.Origin.X, block.Origin.Y, block.Origin.Z],
                        Attributes = Attributes(block, transaction) is { Count: > 0 } attributes ? attributes : null,
                        References = counts?.GetValueOrDefault(block.ObjectId),
                    }),
                ],
            };
            return new Response
            {
                Id = context.RequestId,
                Result = JsonSerializer.SerializeToElement(list, ProtocolJsonContext.Default.BlockList),
            };
        };

    // Like create_entities: without the constant ones, which an insert can't change. The type, by
    // DXF name, before opening anything.
    private static List<BlockAttributeInfo> Attributes(BlockTableRecord block, Transaction transaction) =>
        block.HasAttributeDefinitions
            ? [.. block.Cast<ObjectId>()
                .Where(id => id.ObjectClass.DxfName == "ATTDEF")
                .Select(id => (AttributeDefinition)transaction.GetObject(id, OpenMode.ForRead))
                .Where(definition => !definition.Constant)
                .Select(definition => new BlockAttributeInfo
                {
                    Tag = definition.Tag,
                    Prompt = definition.Prompt is { Length: > 0 } prompt ? prompt : null,
                    Default = definition.TextString is { Length: > 0 } text ? EntityFormat.Cut(text).Content : null,
                })]
            : [];

    // ponytail: one step, so AutoCAD waits for the whole scan, like list_layers' counts. Use the
    // batch runner's slices if large drawings make AutoCAD freeze.
    private static Dictionary<ObjectId, int> CountInserts(Database database, Transaction transaction)
    {
        var counts = new Dictionary<ObjectId, int>();
        foreach (ObjectId blockId in (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead))
        {
            var block = (BlockTableRecord)transaction.GetObject(blockId, OpenMode.ForRead);
            if (!block.IsLayout)
            {
                continue;
            }

            // A dynamic block's inserts use anonymous copies of it: they count for the block, like
            // query_entities' block filter.
            foreach (ObjectId id in block)
            {
                if (id.ObjectClass.DxfName == "INSERT" && transaction.GetObject(id, OpenMode.ForRead) is BlockReference insert)
                {
                    counts[insert.DynamicBlockTableRecord] = counts.GetValueOrDefault(insert.DynamicBlockTableRecord) + 1;
                }
            }
        }

        return counts;
    }
}
