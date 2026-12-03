using System.ComponentModel;
using System.Text.Json;
using AutocadMcp.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>Tools about the whole drawing.</summary>
internal static class DrawingTools
{
    // SRV-07 (#51) will make it configurable.
    private const int TimeoutMs = 120_000;

    private static readonly JsonElement NoParams = JsonElement.Parse("{}");

    [McpServerTool(
        Name = "get_drawing_info", Title = "Get drawing info", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Describes the drawing that is open in AutoCAD: its file, units, extents, what model space contains, "
        + "and how many layers, blocks and layouts it has. Also lists the open drawings. "
        + "Use it first, to learn about the drawing before using other tools.")]
    public static async Task<DrawingInfo> GetDrawingInfo(McpServer server, CancellationToken cancellationToken)
    {
        var result = await Autocad.RunAsync(server, DrawingInfo.Method, NoParams, TimeoutMs, cancellationToken);
        return result.Deserialize(ProtocolJsonContext.Default.DrawingInfo)
            ?? throw new InvalidOperationException("The plugin's result is null.");
    }
}
