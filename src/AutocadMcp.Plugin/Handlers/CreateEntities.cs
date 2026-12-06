using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The create_entities method (TOOL-06), through the batch runner (PLG-04). Each item checks
/// everything before its first change, so that an item that fails changed nothing.
/// </summary>
internal static class CreateEntities
{
    private const string ModelSpace = "Model";

    public static Func<EntityCreation, Func<HandlerContext<Document>, Response?>> Create(Action<string> log) =>
        parameters => BatchRunner.Start<NewEntity, Document, Transaction>(
            parameters.Items,
            drawing => drawing.Database.TransactionManager.StartTransaction(),
            transaction => transaction.Commit(),
            (item, drawing, transaction) => Process(item, parameters, drawing.Database, transaction),
            TimeProvider.System,
            log);

    [SuppressMessage("Reliability", "CA2000", Justification = "AddNewlyCreatedDBObject gives the new entity to the transaction, which disposes it.")]
    private static ItemOutcome Process(NewEntity item, EntityCreation call, Database database, Transaction transaction)
    {
        // The server checks the items too, with their position in the whole call.
        var color = item.Color is { } text ? EntityFormat.ParseColor(text) : null;
        if (item.Problem() is { } problem)
        {
            return Refused(problem);
        }

        if (item.Color is not null && color is null)
        {
            return Refused(EntityFormat.WrongColor(item.Color));
        }

        if (Space(call.Space, database, transaction) is not { } space)
        {
            var layouts = (DBDictionary)transaction.GetObject(database.LayoutDictionaryId, OpenMode.ForRead);
            return Missing($"No layout is named {call.Space}. Use {string.Join(", ", layouts.Cast<DBDictionaryEntry>().Select(entry => entry.Key).Take(20))}.");
        }

        var layers = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
        var newLayer = item.Layer is { } layer && !layers.Has(layer) ? layer : null;
        if (newLayer is not null && !call.CreateMissingLayers)
        {
            return Missing($"No layer is named {newLayer}. Create it with manage_layers, or call again with createMissingLayers.");
        }

        if (ManageLayers.InvalidName(newLayer) is { } invalid)
        {
            return Refused(invalid);
        }

        var linetypes = (LinetypeTable)transaction.GetObject(database.LinetypeTableId, OpenMode.ForRead);
        if (item.Linetype is { } linetype && !linetypes.Has(linetype))
        {
            return Missing($"The linetype {linetype} isn't loaded in the drawing.");
        }

        var block = ObjectId.Null;
        List<AttributeDefinition> definitions = [];
        if (item.Block is { } name)
        {
            var blocks = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
            if (!blocks.Has(name) || ((BlockTableRecord)transaction.GetObject(blocks[name], OpenMode.ForRead)).IsLayout)
            {
                return Missing($"No block is named {name}.");
            }

            block = blocks[name];
            definitions = Definitions(block, transaction);
            if (item.Attributes?.FirstOrDefault(value => !definitions.Exists(definition => Same(definition, value))) is { } unknown)
            {
                return Missing(definitions.Count == 0
                    ? $"The block {name} has no attributes."
                    : $"The block {name} has no attribute {unknown.Tag}. Its attributes are {string.Join(", ", definitions.Select(definition => definition.Tag).Distinct().Take(20))}.");
            }
        }

        // Everything was checked: from here, the item changes the drawing.
        if (newLayer is not null)
        {
            ManageLayers.AddLayer(newLayer, database, layers, transaction);
        }

        Entity entity = item.Type switch
        {
            EntityType.Line => new Line(),
            EntityType.Circle => new Circle(),
            EntityType.Arc => new Arc(),
            EntityType.Lwpolyline => new Polyline(),
            EntityType.Text => new DBText(),
            EntityType.Mtext => new MText(),
            EntityType.Insert => new BlockReference(Point3d.Origin, block),
            _ => throw new ArgumentOutOfRangeException(nameof(item), item.Type, "Unknown type."),
        };

        // First, so that it doesn't replace what the item gives. By id below: the entity isn't in the
        // drawing yet.
        entity.SetDatabaseDefaults(database);
        Shape(entity, item, database, transaction);
        if (item.Layer is { } layerName)
        {
            entity.LayerId = layers[layerName];
        }

        if (color is { } parsed)
        {
            entity.Color = ToColor(parsed);
        }

        if (item.Linetype is { } linetypeName)
        {
            entity.LinetypeId = linetypes[linetypeName];
        }

        ((BlockTableRecord)transaction.GetObject(space, OpenMode.ForWrite)).AppendEntity(entity);
        transaction.AddNewlyCreatedDBObject(entity, true);
        if (entity is BlockReference reference)
        {
            AddAttributes(reference, definitions, item.Attributes, database, transaction);
        }

        return ItemOutcome.Created(entity.Handle.ToString(CultureInfo.InvariantCulture));
    }

    private static ItemOutcome Refused(string why) => ItemOutcome.Failed(ErrorCode.InvalidArguments, why);

    private static ItemOutcome Missing(string what) => ItemOutcome.Failed(ErrorCode.NotFound, what);

    private static ObjectId? Space(string? layout, Database database, Transaction transaction)
    {
        if (layout is null || layout.Equals(ModelSpace, StringComparison.OrdinalIgnoreCase))
        {
            return SymbolUtilityServices.GetBlockModelSpaceId(database);
        }

        var layouts = (DBDictionary)transaction.GetObject(database.LayoutDictionaryId, OpenMode.ForRead);
        return layouts.Contains(layout) ? ((Layout)transaction.GetObject(layouts.GetAt(layout), OpenMode.ForRead)).BlockTableRecordId : null;
    }

    // The type, by DXF name, before opening anything: a block can have many entities.
    private static List<AttributeDefinition> Definitions(ObjectId block, Transaction transaction)
    {
        var record = (BlockTableRecord)transaction.GetObject(block, OpenMode.ForRead);
        return record.HasAttributeDefinitions
            ? [.. record.Cast<ObjectId>()
                .Where(id => id.ObjectClass.DxfName == "ATTDEF")
                .Select(id => (AttributeDefinition)transaction.GetObject(id, OpenMode.ForRead))
                .Where(definition => !definition.Constant)]
            : [];
    }

    private static bool Same(AttributeDefinition definition, AttributeValue value) =>
        definition.Tag.Equals(value.Tag, StringComparison.OrdinalIgnoreCase);

    // The item's geometry. Problem() made sure that it has every field that its type needs.
    private static void Shape(Entity entity, NewEntity item, Database database, Transaction transaction)
    {
        switch (entity)
        {
            case Line line:
                line.StartPoint = Point(item.Start!);
                line.EndPoint = Point(item.End!);
                break;
            case Arc arc:
                arc.Center = Point(item.Center!);
                arc.Radius = item.Radius!.Value;
                arc.StartAngle = EntityFormat.Radians(item.StartAngle!.Value);
                arc.EndAngle = EntityFormat.Radians(item.EndAngle!.Value);
                break;
            case Circle circle:
                circle.Center = Point(item.Center!);
                circle.Radius = item.Radius!.Value;
                break;
            case Polyline polyline:
                for (var i = 0; i < item.Vertices!.Count; i++)
                {
                    polyline.AddVertexAt(i, new Point2d(item.Vertices[i][0], item.Vertices[i][1]), item.Bulges?[i] ?? 0, 0, 0);
                }

                polyline.Elevation = Point(item.Vertices[0]).Z;
                polyline.Closed = item.Closed ?? false;
                break;
            case DBText text:
                text.TextStyleId = database.Textstyle;
                text.Position = Point(item.Position!);
                text.TextString = item.Content;
                text.Height = item.Height ?? TextHeight(database, transaction);
                text.Rotation = EntityFormat.Radians(item.Rotation ?? 0);
                break;
            case MText text:
                text.TextStyleId = database.Textstyle;
                text.Location = Point(item.Position!);
                text.Contents = EntityFormat.MTextContents(item.Content!);
                text.TextHeight = item.Height ?? TextHeight(database, transaction);
                text.Rotation = EntityFormat.Radians(item.Rotation ?? 0);
                break;
            case BlockReference reference:
                reference.Position = Point(item.Position!);
                reference.Rotation = EntityFormat.Radians(item.Rotation ?? 0);
                reference.ScaleFactors = item.Scale is { } scale ? new Scale3d(scale[0], scale[1], scale[2]) : new Scale3d(1);
                break;
        }
    }

    /// <summary>A color that <see cref="EntityFormat.ParseColor"/> gave.</summary>
    internal static Color ToColor((short? Index, byte Red, byte Green, byte Blue) color) =>
        color.Index switch
        {
            256 => Color.FromColorIndex(ColorMethod.ByLayer, 256),
            0 => Color.FromColorIndex(ColorMethod.ByBlock, 0),
            { } aci => Color.FromColorIndex(ColorMethod.ByAci, aci),
            null => Color.FromRgb(color.Red, color.Green, color.Blue),
        };

    internal static Point3d Point(IReadOnlyList<double> point) => new(point[0], point[1], point.Count == 3 ? point[2] : 0);

    // Like AutoCAD's TEXT command: the current style's height if it has one, or else TEXTSIZE.
    private static double TextHeight(Database database, Transaction transaction) =>
        ((TextStyleTableRecord)transaction.GetObject(database.Textstyle, OpenMode.ForRead)).TextSize is > 0 and var height
            ? height
            : database.Textsize;

    [SuppressMessage("Reliability", "CA2000", Justification = "AddNewlyCreatedDBObject gives each attribute to the transaction, which disposes it.")]
    private static void AddAttributes(
        BlockReference reference, List<AttributeDefinition> definitions, IReadOnlyList<AttributeValue>? values, Database database, Transaction transaction)
    {
        foreach (var definition in definitions)
        {
            var attribute = new AttributeReference();
            attribute.SetAttributeFromBlock(definition, reference.BlockTransform);
            if (values?.LastOrDefault(value => Same(definition, value)) is { } given)
            {
                attribute.TextString = given.Value;
            }

            // The drawing may not be AutoCAD's working database: say which one to use.
            if (!attribute.IsDefaultAlignment)
            {
                attribute.AdjustAlignment(database);
            }

            reference.AttributeCollection.AppendAttribute(attribute);
            transaction.AddNewlyCreatedDBObject(attribute, true);
        }
    }
}
