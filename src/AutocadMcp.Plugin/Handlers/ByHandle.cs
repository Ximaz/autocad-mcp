using Autodesk.AutoCAD.DatabaseServices;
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
}
