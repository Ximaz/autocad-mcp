using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The import_blocks method (TOOL-10): copies block definitions from a library drawing into the
/// drawing, in one step. The library is read on the side, never in the editor, and never saved.
/// </summary>
internal static class ImportBlocks
{
    public static Handler<BlockImport, Document> Create() =>
        (parameters, context) =>
        {
            var path = parameters.Path;
            if (!File.Exists(path))
            {
                return Response.Failure(context.RequestId, ErrorCode.NotFound, $"No file is at {path}.");
            }

            using var library = new Database(false, true);
            try
            {
                library.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, null);

                // Reads it all now, and lets the file go.
                library.CloseInput(true);
            }
            catch (Autodesk.AutoCAD.Runtime.Exception e)
            {
                return Response.Failure(
                    context.RequestId, ErrorCode.InvalidArguments, $"AutoCAD can't read {path} as a drawing ({e.ErrorStatus}).");
            }

            List<(string Name, ObjectId Id)> selected;
            if (parameters.WholeDrawing)
            {
                if (WholeDrawing(library, path, out var block) is { } problem)
                {
                    return Response.Failure(context.RequestId, ErrorCode.InvalidArguments, problem);
                }

                selected = [block];
            }
            else
            {
                var available = Available(library);
                if (parameters.Blocks?.FirstOrDefault(name => !available.ContainsKey(name)) is { } missing)
                {
                    return Response.Failure(context.RequestId, ErrorCode.NotFound, $"{path} has no block named {missing} to import.");
                }

                selected = parameters.Blocks is { } names
                    ? [.. names.Distinct(StringComparer.OrdinalIgnoreCase).Select(name => available[name])]
                    : [.. available.Values];
            }

            var database = context.Drawing.Database;
            List<(string Name, ObjectId Id)> existing;
            using (var transaction = database.TransactionManager.StartOpenCloseTransaction())
            {
                var table = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
                existing = [.. selected.Where(block => table.Has(block.Name))];
            }

            List<(string Name, ObjectId Id)> copied = parameters.ReplaceExisting ? selected : [.. selected.Except(existing)];
            if (copied.Count > 0)
            {
                // ponytail: Replace is the cloning's rule for every record with the same name, so the
                // drawing's layers and styles that the blocks use may take the library's settings.
                // TST-07's test tells; replace the blocks' contents alone if it matters.
                using var ids = new ObjectIdCollection([.. copied.Select(block => block.Id)]);
                using var mapping = new IdMapping();
                library.WblockCloneObjects(
                    ids,
                    database.BlockTableId,
                    mapping,
                    parameters.ReplaceExisting ? DuplicateRecordCloning.Replace : DuplicateRecordCloning.Ignore,
                    false);
            }

            var result = new ImportedBlocks
            {
                Imported = [.. copied.Select(block => block.Name)],
                Skipped = parameters.ReplaceExisting ? [] : [.. existing.Select(block => block.Name)],
            };
            return new Response
            {
                Id = context.RequestId,
                Result = JsonSerializer.SerializeToElement(result, ProtocolJsonContext.Default.ImportedBlocks),
            };
        };

    // Those that list_blocks would list, without external references, by name, ignoring case like AutoCAD.
    private static Dictionary<string, (string Name, ObjectId Id)> Available(Database library)
    {
        using var transaction = library.TransactionManager.StartOpenCloseTransaction();
        return ((BlockTable)transaction.GetObject(library.BlockTableId, OpenMode.ForRead)).Cast<ObjectId>()
            .Select(id => (BlockTableRecord)transaction.GetObject(id, OpenMode.ForRead))
            .Where(block => !block.IsLayout && !block.IsAnonymous && !block.IsFromExternalReference && !block.IsDependent)
            .ToDictionary(block => block.Name, block => (block.Name, block.ObjectId), StringComparer.OrdinalIgnoreCase);
    }

    // Makes the library's model space into one block of the library, named after the file, with the
    // library's insertion base point and units, like AutoCAD's INSERT of a file. Then it is copied
    // like the others, so the same rules apply.
    [SuppressMessage("Reliability", "CA2000", Justification = "AddNewlyCreatedDBObject gives the new block to the transaction, which disposes it.")]
    private static string? WholeDrawing(Database library, string path, out (string Name, ObjectId Id) made)
    {
        made = default;
        var name = Path.GetFileNameWithoutExtension(path);
        try
        {
            SymbolUtilityServices.ValidateSymbolName(name, allowVerticalBar: false);
        }
        catch (Autodesk.AutoCAD.Runtime.Exception)
        {
            return $"The file's name, {name}, isn't a valid block name: AutoCAD refuses characters like < > / \\ \" : ; ? * | , = `.";
        }

        using var transaction = library.TransactionManager.StartTransaction();
        var table = (BlockTable)transaction.GetObject(library.BlockTableId, OpenMode.ForRead);
        if (table.Has(name))
        {
            return $"{path} already has a block named {name}: give its name in blocks, without wholeDrawing.";
        }

        var block = new BlockTableRecord { Name = name, Origin = library.Insbase, Units = library.Insunits };
        table.UpgradeOpen();
        var id = table.Add(block);
        transaction.AddNewlyCreatedDBObject(block, true);
        var modelSpace = (BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(library), OpenMode.ForRead);
        using var entities = new ObjectIdCollection([.. modelSpace.Cast<ObjectId>()]);
        using var mapping = new IdMapping();
        library.DeepCloneObjects(entities, id, mapping, false);
        transaction.Commit();
        made = (name, id);
        return null;
    }
}
