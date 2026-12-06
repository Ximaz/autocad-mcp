using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>The delete_entities method (TOOL-08), by handle, through the batch runner (PLG-04).</summary>
internal static class DeleteEntities
{
    public static Func<EntityDeletion, Func<HandlerContext<Document>, Response?>> Create(Action<string> log) =>
        parameters => BatchRunner.Start<string, Document, Transaction>(
            parameters.Handles,
            drawing => drawing.Database.TransactionManager.StartTransaction(),
            transaction => transaction.Commit(),
            (handle, drawing, transaction) => Process(handle, drawing.Database, transaction),
            TimeProvider.System,
            log);

    private static ItemOutcome Process(string handle, Database database, Transaction transaction)
    {
        if (!ByHandle.TryUnlocked(database, transaction, handle, "deleted", out var entity, out var failure))
        {
            return failure;
        }

        transaction.GetObject(entity.ObjectId, OpenMode.ForWrite).Erase();
        return ItemOutcome.Done;
    }
}
