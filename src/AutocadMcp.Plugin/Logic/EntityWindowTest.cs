using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Logic;

/// <summary>The part of query_entities that doesn't need AutoCAD.</summary>
internal static class EntityWindowTest
{
    /// <summary>
    /// If an entity with this bounding box is in the window: fully inside, or for a crossing
    /// window, touching it. The edges are part of the window.
    /// </summary>
    public static bool Contains(EntityWindow window, double minX, double minY, double maxX, double maxY) =>
        window.Crossing
            ? minX <= window.MaxX && maxX >= window.MinX && minY <= window.MaxY && maxY >= window.MinY
            : minX >= window.MinX && maxX <= window.MaxX && minY >= window.MinY && maxY <= window.MaxY;
}
