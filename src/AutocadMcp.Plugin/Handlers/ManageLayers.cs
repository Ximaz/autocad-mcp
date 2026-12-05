using System.Diagnostics.CodeAnalysis;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The manage_layers method (TOOL-03): creates, updates and deletes layers, through the batch
/// runner (PLG-04). Each item checks everything before its first change, so that an item that
/// fails changed nothing.
/// </summary>
internal static class ManageLayers
{
    public static Func<LayerChanges, Func<HandlerContext<Document>, Response?>> Create(Action<string> log) =>
        parameters => BatchRunner.Start<LayerChange, Document, Transaction>(
            parameters.Items,
            drawing => drawing.Database.TransactionManager.StartTransaction(),
            transaction => transaction.Commit(),
            Process,
            TimeProvider.System,
            log);

    [SuppressMessage("Reliability", "CA2000", Justification = "AddNewlyCreatedDBObject gives the new layer to the transaction, which disposes it.")]
    private static ItemOutcome Process(LayerChange change, Document drawing, Transaction transaction)
    {
        if ((LayerFormat.Problem(change) ?? InvalidName(change.Action == LayerAction.Create ? change.Name : change.NewName)) is { } problem)
        {
            return Refused(problem);
        }

        var database = drawing.Database;
        var layers = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
        var linetypes = (LinetypeTable)transaction.GetObject(database.LinetypeTableId, OpenMode.ForRead);
        if (change.Linetype is { } linetype)
        {
            if (SymbolUtilityServices.IsLinetypeByLayerName(linetype) || SymbolUtilityServices.IsLinetypeByBlockName(linetype))
            {
                return Refused("A layer's linetype can't be ByLayer or ByBlock.");
            }

            if (!linetypes.Has(linetype))
            {
                return ItemOutcome.Failed(ErrorCode.NotFound, $"The linetype {linetype} isn't loaded in the drawing.");
            }
        }

        if (change.Action == LayerAction.Create)
        {
            if (layers.Has(change.Name))
            {
                return Refused($"A layer named {change.Name} already exists.");
            }

            Apply(change, AddLayer(change.Name, database, layers, transaction), linetypes);
            return ItemOutcome.Done;
        }

        if (!layers.Has(change.Name))
        {
            return ItemOutcome.Failed(ErrorCode.NotFound, $"No layer is named {change.Name}.");
        }

        var id = layers[change.Name];
        var layer = (LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead);
        if ((change.Action == LayerAction.Delete ? WhyNotDelete(layer, database) : WhyNotUpdate(change, layer, layers)) is { } why)
        {
            return Refused(why);
        }

        layer.UpgradeOpen();
        if (change.Action == LayerAction.Delete)
        {
            layer.Erase();
        }
        else
        {
            Apply(change, layer, linetypes);
        }

        return ItemOutcome.Done;
    }

    private static ItemOutcome Refused(string why) => ItemOutcome.Failed(ErrorCode.InvalidArguments, why);

    /// <summary>Adds a layer with AutoCAD's defaults: white, and Continuous.</summary>
    [SuppressMessage("Reliability", "CA2000", Justification = "AddNewlyCreatedDBObject gives the new layer to the transaction, which disposes it.")]
    internal static LayerTableRecord AddLayer(string name, Database database, LayerTable layers, Transaction transaction)
    {
        var layer = new LayerTableRecord
        {
            Name = name,
            Color = Color.FromColorIndex(ColorMethod.ByAci, 7),
            LinetypeObjectId = database.ContinuousLinetype,
        };
        layers.UpgradeOpen();
        layers.Add(layer);
        transaction.AddNewlyCreatedDBObject(layer, true);
        return layer;
    }

    internal static string? InvalidName(string? name)
    {
        try
        {
            if (name is not null)
            {
                SymbolUtilityServices.ValidateSymbolName(name, allowVerticalBar: false);
            }

            return null;
        }
        catch (Autodesk.AutoCAD.Runtime.Exception)
        {
            return $"{name} isn't a valid layer name: AutoCAD refuses characters like < > / \\ \" : ; ? * | , = `.";
        }
    }

    private static string? WhyNotDelete(LayerTableRecord layer, Database database)
    {
        if (Special(layer) is { } special)
        {
            return $"{special} can't be deleted.";
        }

        if (layer.ObjectId == database.Clayer)
        {
            return $"{layer.Name} is the current layer, so it can't be deleted.";
        }

        // Purge keeps only what nothing uses: entities, blocks' entities or other objects.
        using var unused = new ObjectIdCollection([layer.ObjectId]);
        database.Purge(unused);
        return unused.Count == 0 ? $"{layer.Name} is in use, so it can't be deleted." : null;
    }

    private static string? WhyNotUpdate(LayerChange change, LayerTableRecord layer, LayerTable layers)
    {
        if (change.NewName is { } newName)
        {
            if (Special(layer) is { } special)
            {
                return $"{special} can't be renamed.";
            }

            // The same layer, for a change of case.
            if (layers.Has(newName) && layers[newName] != layer.ObjectId)
            {
                return $"A layer named {newName} already exists.";
            }
        }

        return change.Frozen == true && layer.ObjectId == layer.Database.Clayer
            ? $"{layer.Name} is the current layer, so it can't be frozen."
            : null;
    }

    // The layers that AutoCAD never lets anyone rename or delete.
    private static string? Special(LayerTableRecord layer) =>
        SymbolUtilityServices.IsLayerZeroName(layer.Name) ? "Layer 0"
        : SymbolUtilityServices.IsLayerDefpointsName(layer.Name) ? "Layer Defpoints"
        : layer.IsDependent ? $"{layer.Name} comes from an xref, so it"
        : null;

    private static void Apply(LayerChange change, LayerTableRecord layer, LinetypeTable linetypes)
    {
        if (change.NewName is { } newName)
        {
            layer.Name = newName;
        }

        if (change.Color is { } text && LayerFormat.ParseColor(text) is var (index, red, green, blue))
        {
            layer.Color = index is { } aci ? Color.FromColorIndex(ColorMethod.ByAci, aci) : Color.FromRgb(red, green, blue);
        }

        if (change.Linetype is { } linetype)
        {
            layer.LinetypeObjectId = linetypes[linetype];
        }

        if (change.Lineweight is { } millimeters && LayerFormat.LineweightCode(millimeters) is { } code)
        {
            layer.LineWeight = (LineWeight)code;
        }

        if (change.On is { } on)
        {
            layer.IsOff = !on;
        }

        if (change.Frozen is { } frozen)
        {
            layer.IsFrozen = frozen;
        }

        if (change.Locked is { } locked)
        {
            layer.IsLocked = locked;
        }

        if (change.Plottable is { } plottable)
        {
            layer.IsPlottable = plottable;
        }
    }
}
