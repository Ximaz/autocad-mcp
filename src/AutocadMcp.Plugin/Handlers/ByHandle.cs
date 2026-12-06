using System.Diagnostics.CodeAnalysis;
using Autodesk.AutoCAD.DatabaseServices;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>Finds objects by their handle (PLG-05).</summary>
internal static class ByHandle
{
    /// <summary>
    /// The object with this handle, or null if the drawing has none or it is erased: the
    /// handler then gives that item <see cref="ErrorCode.NotFound"/>.
    /// </summary>
    /// <param name="handle">Already checked by the params type, with <see cref="EntityHandle.TryParse"/>.</param>
    public static ObjectId? Find(Database database, string handle) =>
        EntityHandle.TryParse(handle, out var value)
        && database.TryGetObjectId(new Handle(value), out var id)
        && !id.IsErased
            ? id
            : null;

    /// <summary>
    /// Opens for read the entity that a batch item changes, unless the drawing has no entity with
    /// this handle (<see cref="ErrorCode.NotFound"/>) or it is on a locked layer
    /// (<see cref="ErrorCode.InvalidArguments"/>): then gives the item's failure.
    /// </summary>
    /// <param name="change">What the item does to it, for the message, like "deleted".</param>
    public static bool TryUnlocked(
        Database database,
        Transaction transaction,
        string handle,
        string change,
        [NotNullWhen(true)] out Entity? entity,
        [NotNullWhen(false)] out ItemOutcome? failure)
    {
        // A handle can also be a layer's, for example.
        entity = Find(database, handle) is { } id ? transaction.GetObject(id, OpenMode.ForRead) as Entity : null;
        if (entity is null)
        {
            failure = ItemOutcome.Failed(ErrorCode.NotFound, $"No entity has the handle {handle}, or it was erased.");
            return false;
        }

        // Someone locked it on purpose: the model must not unlock it on its own.
        var layer = (LayerTableRecord)transaction.GetObject(entity.LayerId, OpenMode.ForRead);
        if (layer.IsLocked)
        {
            entity = null;
            failure = ItemOutcome.Failed(
                ErrorCode.InvalidArguments,
                $"{handle} is on the locked layer {layer.Name}, so it wasn't {change}. Ask the user before unlocking the layer.");
            return false;
        }

        failure = null;
        return true;
    }
}
