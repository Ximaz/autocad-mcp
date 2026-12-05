using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The get_entities method (TOOL-05): the details of each entity, in the order of its handle.
/// Reads only, in one step: a request has at most <see cref="EntityDetailsQuery.MaxHandles"/> handles.
/// </summary>
internal static class GetEntities
{
    public static Handler<EntityDetailsQuery, Document> Create() =>
        (query, context) =>
        {
            var database = context.Drawing.Database;
            using var transaction = database.TransactionManager.StartOpenCloseTransaction();
            var list = new EntityDetailsList
            {
                Entities = [.. query.Handles.Select(handle => Details(handle, database, transaction))],
            };
            return new Response
            {
                Id = context.RequestId,
                Result = JsonSerializer.SerializeToElement(list, ProtocolJsonContext.Default.EntityDetailsList),
            };
        };

    private static EntityDetails Details(string handle, Database database, Transaction transaction)
    {
        // A handle can also be a layer's, for example.
        if (ByHandle.Find(database, handle) is not { } id || transaction.GetObject(id, OpenMode.ForRead) is not Entity entity)
        {
            return new EntityDetails { Handle = handle, Error = ErrorCode.NotFound };
        }

        var type = id.ObjectClass.DxfName;
        var color = entity.Color;
        var common = new EntityDetails
        {
            Handle = handle,
            Type = type,
            Layer = entity.Layer,
            Color = LayerFormat.Color(
                color.ColorMethod switch
                {
                    ColorMethod.ByLayer => 256,
                    ColorMethod.ByBlock => 0,
                    ColorMethod.ByAci => color.ColorIndex,
                    _ => null,
                },
                color.Red,
                color.Green,
                color.Blue),
            Linetype = entity.Linetype,
            Lineweight = EntityFormat.Lineweight((int)entity.LineWeight),
        };

        // By DXF name, because other types derive from these: a table is a BlockReference.
        return (type, entity) switch
        {
            ("LINE", Line line) => common with { Start = Point(line.StartPoint), End = Point(line.EndPoint) },
            ("CIRCLE", Circle circle) => common with { Center = Point(circle.Center), Radius = circle.Radius },
            ("ARC", Arc arc) => common with
            {
                Center = Point(arc.Center),
                Radius = arc.Radius,
                StartAngle = EntityFormat.Degrees(arc.StartAngle),
                EndAngle = EntityFormat.Degrees(arc.EndAngle),
            },
            ("LWPOLYLINE", Polyline polyline) => Vertices(common, polyline),
            ("TEXT", DBText text) => Content(common, text.TextString) with
            {
                Position = Point(text.Position),
                Height = text.Height,
                Rotation = EntityFormat.Degrees(text.Rotation),
            },
            ("MTEXT", MText text) => Content(common, text.Text) with
            {
                Position = Point(text.Location),
                Height = text.TextHeight,
                Rotation = EntityFormat.Degrees(text.Rotation),
            },
            ("INSERT", BlockReference insert) => Insert(common, insert, transaction),
            _ => common,
        };
    }

    private static double[] Point(Point3d point) => [point.X, point.Y, point.Z];

    private static EntityDetails Content(EntityDetails common, string text)
    {
        var (content, length) = EntityFormat.Cut(text);
        return common with { Content = content, ContentLength = length };
    }

    private static EntityDetails Vertices(EntityDetails common, Polyline polyline)
    {
        var given = Math.Min(polyline.NumberOfVertices, EntityDetails.MaxVertices);
        var bulges = Enumerable.Range(0, given).Select(polyline.GetBulgeAt).ToList();
        return common with
        {
            Vertices = [.. Enumerable.Range(0, given).Select(i => Point(polyline.GetPoint3dAt(i)))],
            VertexCount = polyline.NumberOfVertices,
            Bulges = bulges.Any(bulge => bulge != 0) ? bulges : null,
            Closed = polyline.Closed,
        };
    }

    private static EntityDetails Insert(EntityDetails common, BlockReference insert, Transaction transaction)
    {
        var attributes = new Dictionary<string, string>();
        foreach (ObjectId attributeId in insert.AttributeCollection)
        {
            if (!attributeId.IsErased)
            {
                var attribute = (AttributeReference)transaction.GetObject(attributeId, OpenMode.ForRead);
                attributes.TryAdd(attribute.Tag, EntityFormat.Cut(attribute.TextString).Content);
            }
        }

        var scale = insert.ScaleFactors;
        return common with
        {
            Block = ((BlockTableRecord)transaction.GetObject(insert.DynamicBlockTableRecord, OpenMode.ForRead)).Name,
            Position = Point(insert.Position),
            Rotation = EntityFormat.Degrees(insert.Rotation),
            Scale = [scale.X, scale.Y, scale.Z],
            Attributes = attributes.Count > 0 ? attributes : null,
        };
    }
}
