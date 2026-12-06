using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The modify_entities method (TOOL-07), through the batch runner (PLG-04). Each item checks
/// everything before its first change, so that an item that fails changed nothing.
/// </summary>
internal static class ModifyEntities
{
    public static Func<EntityChanges, Func<HandlerContext<Document>, Response?>> Create(Action<string> log) =>
        parameters => BatchRunner.Start<EntityChange, Document, Transaction>(
            parameters.Items,
            drawing => drawing.Database.TransactionManager.StartTransaction(),
            transaction => transaction.Commit(),
            (item, drawing, transaction) => Process(item, drawing.Database, transaction),
            TimeProvider.System,
            log);

    private static ItemOutcome Process(EntityChange item, Database database, Transaction transaction)
    {
        // The server checks the items too, with their position in the whole call.
        var color = item.Color is { } colorText ? EntityFormat.ParseColor(colorText) : null;
        var lineweight = item.Lineweight is { } lineweightText ? EntityFormat.LineweightCode(lineweightText) : null;
        if ((item.Problem()
            ?? (color is null && item.Color is { } wrongColor ? EntityFormat.WrongColor(wrongColor) : null)
            ?? (lineweight is null && item.Lineweight is { } wrongLineweight ? EntityFormat.WrongLineweight(wrongLineweight) : null)) is { } problem)
        {
            return Refused(problem);
        }

        // A handle can also be a layer's, for example.
        if (ByHandle.Find(database, item.Handle) is not { } id || transaction.GetObject(id, OpenMode.ForRead) is not Entity entity)
        {
            return Missing($"No entity has the handle {item.Handle}, or it was erased.");
        }

        // Someone locked it on purpose: the model must not unlock it on its own.
        var type = id.ObjectClass.DxfName;
        var layer = (LayerTableRecord)transaction.GetObject(entity.LayerId, OpenMode.ForRead);
        if (layer.IsLocked)
        {
            return Refused($"{item.Handle} is on the locked layer {layer.Name}, so it wasn't changed. Ask the user before unlocking the layer.");
        }

        var layers = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
        if (item.Layer is { } layerName && !layers.Has(layerName))
        {
            return Missing($"No layer is named {layerName}. Create it with manage_layers.");
        }

        var linetypes = (LinetypeTable)transaction.GetObject(database.LinetypeTableId, OpenMode.ForRead);
        if (item.Linetype is { } linetype && !linetypes.Has(linetype))
        {
            return Missing($"The linetype {linetype} isn't loaded in the drawing.");
        }

        if (item.Content is { } content && (type is not ("TEXT" or "MTEXT") || (type == "TEXT" && content.AsSpan().IndexOfAny('\n', '\r') >= 0)))
        {
            return Refused(type is "TEXT" ? "TEXT has one line: use MTEXT for several." : $"content is only for TEXT and MTEXT, and {item.Handle} is a {type}.");
        }

        List<(AttributeReference Attribute, string Value)> values = [];
        if (item.Attributes is { } given)
        {
            if (type != "INSERT")
            {
                return Refused($"attributes are only for INSERT, and {item.Handle} is a {type}.");
            }

            var attributes = ((BlockReference)entity).AttributeCollection.Cast<ObjectId>()
                .Where(attributeId => !attributeId.IsErased)
                .Select(attributeId => (AttributeReference)transaction.GetObject(attributeId, OpenMode.ForRead))
                .ToList();
            foreach (var value in given)
            {
                if (attributes.Find(attribute => attribute.Tag.Equals(value.Tag, StringComparison.OrdinalIgnoreCase)) is not { } attribute)
                {
                    return Missing(attributes.Count == 0
                        ? $"The insert {item.Handle} has no attributes."
                        : $"The insert {item.Handle} has no attribute {value.Tag}. Its attributes are {string.Join(", ", attributes.Select(attribute => attribute.Tag).Distinct().Take(20))}.");
                }

                values.Add((attribute, value.Value));
            }
        }

        // Everything was checked: from here, the item changes the drawing. By id, because the same
        // entity can be in several items of a transaction.
        entity = (Entity)transaction.GetObject(id, OpenMode.ForWrite);
        if (item.Layer is { } newLayer)
        {
            entity.LayerId = layers[newLayer];
        }

        if (color is { } parsed)
        {
            entity.Color = CreateEntities.ToColor(parsed);
        }

        if (item.Linetype is { } newLinetype)
        {
            entity.LinetypeId = linetypes[newLinetype];
        }

        if (lineweight is { } code)
        {
            entity.LineWeight = (LineWeight)code;
        }

        if (Transform(item) is { } transform)
        {
            entity.TransformBy(transform);
        }

        switch (entity)
        {
            case MText text when item.Content is { } plain:
                text.Contents = EntityFormat.MTextContents(plain);
                break;
            case DBText text when item.Content is { } plain:
                text.TextString = plain;
                Align(text, database);
                break;
        }

        foreach (var (attribute, value) in values)
        {
            var open = (AttributeReference)transaction.GetObject(attribute.ObjectId, OpenMode.ForWrite);
            open.TextString = value;
            Align(open, database);
        }

        return ItemOutcome.Done;
    }

    private static ItemOutcome Refused(string why) => ItemOutcome.Failed(ErrorCode.InvalidArguments, why);

    private static ItemOutcome Missing(string what) => ItemOutcome.Failed(ErrorCode.NotFound, what);

    private static Matrix3d? Transform(EntityChange item) =>
        item.Move is { } move ? Matrix3d.Displacement(CreateEntities.Point(move).GetAsVector())
        : item.Rotate is { } rotate ? Matrix3d.Rotation(EntityFormat.Radians(rotate.Angle), Vector3d.ZAxis, CreateEntities.Point(rotate.Center))
        : item.Scale is { } scale ? Matrix3d.Scaling(scale.Factor, CreateEntities.Point(scale.Center))
        : null;

    // A centered or right-aligned text keeps its alignment point: AutoCAD moves the text around it.
    // With the drawing's database, because it may not be AutoCAD's working database.
    private static void Align(DBText text, Database database)
    {
        if (!text.IsDefaultAlignment)
        {
            text.AdjustAlignment(database);
        }
    }
}
