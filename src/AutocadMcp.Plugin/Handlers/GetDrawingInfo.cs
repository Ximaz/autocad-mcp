using System.Globalization;
using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using Application = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>The get_drawing_info method: a summary of the drawing. Reads only, in one step.</summary>
internal static class GetDrawingInfo
{
    private const int MostCommonTypes = 10;

    /// <param name="autocadVersion">ACADVER.</param>
    /// <param name="locale">LOCALE.</param>
    /// <param name="pluginVersion">This plugin's version.</param>
    public static Handler<NoParams, Document> Create(string autocadVersion, string locale, string pluginVersion) =>
        (_, context) =>
        {
            var drawing = context.Drawing;
            var database = drawing.Database;
            using var transaction = database.TransactionManager.StartOpenCloseTransaction();

            var modelSpace = (BlockTableRecord)transaction.GetObject(
                SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead);
            var (entities, mostCommon) = DrawingSummary.CountTypes(
                modelSpace.Cast<ObjectId>().Select(id => TypeName(id.ObjectClass)), MostCommonTypes);

            var blocks = 0;
            foreach (ObjectId id in (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead))
            {
                var block = (BlockTableRecord)transaction.GetObject(id, OpenMode.ForRead);
                blocks += block.IsLayout || block.IsAnonymous ? 0 : 1;
            }

            var layouts = 0;
            foreach (DBDictionaryEntry entry in (DBDictionary)transaction.GetObject(database.LayoutDictionaryId, OpenMode.ForRead))
            {
                layouts += ((Layout)transaction.GetObject(entry.Value, OpenMode.ForRead)).ModelType ? 0 : 1;
            }

            var openDrawings = new List<OpenDrawing>();
            foreach (Document document in Application.DocumentManager)
            {
                openDrawings.Add(new OpenDrawing { Name = Path.GetFileName(document.Name), Active = document.IsActive });
            }

            var (min, max) = (database.Extmin, database.Extmax);
            var info = new DrawingInfo
            {
                Name = Path.GetFileName(drawing.Name),
                Path = drawing.IsNamedDrawing ? drawing.Name : null,

                // DBMOD is the active drawing's, and AutoCAD has no other way to know this outside
                // AcMgd. Activating the drawing would disturb the user, who may work in another one.
                Modified = drawing.IsActive
                    ? Convert.ToInt32(Application.GetSystemVariable("DBMOD"), CultureInfo.InvariantCulture) != 0
                    : null,
                Insunits = (int)database.Insunits,
                Units = DrawingSummary.UnitsName((int)database.Insunits),

                // In an empty drawing, EXTMIN is 1e20 and EXTMAX is -1e20.
                Extents = min.X > max.X || min.Y > max.Y || min.Z > max.Z
                    ? null
                    : new Extents { Min = [min.X, min.Y, min.Z], Max = [max.X, max.Y, max.Z] },
                Entities = entities,
                EntityTypes = mostCommon,
                Layers = ((LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead)).Cast<ObjectId>().Count(),
                Blocks = blocks,
                Layouts = layouts,
                CurrentLayer = ((LayerTableRecord)transaction.GetObject(database.Clayer, OpenMode.ForRead)).Name,
                OpenDrawings = openDrawings,
                AutocadVersion = autocadVersion,
                Locale = locale,
                PluginVersion = pluginVersion,
                ProtocolVersion = Handshake.ProtocolVersion,
            };
            return new Response
            {
                Id = context.RequestId,
                Result = JsonSerializer.SerializeToElement(info, ProtocolJsonContext.Default.DrawingInfo),
            };
        };

    // Some classes from other programs have no DXF name.
    private static string TypeName(RXClass type) => type.DxfName is { Length: > 0 } name ? name : type.Name;
}
