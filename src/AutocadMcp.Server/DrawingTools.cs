using System.ComponentModel;
using System.Text.Json;
using AutocadMcp.Protocol;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutocadMcp.Server;

/// <summary>Tools about the whole drawing.</summary>
internal static class DrawingTools
{
    private const string Selected = "selected";

    private static readonly JsonElement NoParams = JsonElement.Parse("{}");

    [McpServerTool(
        Name = "get_drawing_info", Title = "Get drawing info", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Describes this conversation's drawing (see use_drawing): its file, units, extents, what model space "
        + "contains, and how many layers, blocks and layouts it has. Also lists the open drawings. "
        + "Use it first, to learn about the drawing before using other tools.")]
    public static async Task<DrawingInfo> GetDrawingInfo(
        RequestContext<CallToolRequestParams> call, CancellationToken cancellationToken)
    {
        var result = await Autocad.RunAsync(call, DrawingInfo.Method, NoParams, cancellationToken);
        return result.Deserialize(ProtocolJsonContext.Default.DrawingInfo)
            ?? throw new InvalidOperationException("The plugin's result is null.");
    }

    [McpServerTool(
        Name = "use_drawing", Title = "Use a drawing", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description(
        "Chooses the drawing that this conversation works in: the other tools only use that one. "
        + "Give drawing only if the user named a drawing that is open in AutoCAD, or asked for the one selected there. "
        + "Without drawing, it changes nothing. Gives this conversation's drawing and the open drawings.")]
    public static async Task<DrawingChoice> UseDrawing(
        RequestContext<CallToolRequestParams> call,
        [Description("The name or full path of an open drawing, or \"selected\" for the one selected in AutoCAD.")]
        string? drawing = null,
        CancellationToken cancellationToken = default)
    {
        var result = await Autocad.RunAsync(call.Server, DrawingList.Method, NoParams, cancellationToken);
        var open = (result.Deserialize(ProtocolJsonContext.Default.DrawingList)
            ?? throw new InvalidOperationException("The plugin's result is null.")).Drawings;
        var conversations = call.Services!.GetRequiredService<Conversations>();
        if (drawing is not null)
        {
            var chosen = Choose(open, drawing);
            conversations.Use(call, new ChosenDrawing(chosen.Id, chosen.Name));
        }

        var current = conversations.DrawingOf(call);
        return new DrawingChoice
        {
            Drawing = current?.Name,
            Closed = current is not null && open.All(listed => listed.Id != current.Id) ? true : null,
            OpenDrawings = [.. open.Select(listed => new OpenDrawing { Name = listed.Name, Active = listed.Active })],
        };
    }

    private static ListedDrawing Choose(IReadOnlyList<ListedDrawing> open, string wanted)
    {
        if (string.Equals(wanted, Selected, StringComparison.OrdinalIgnoreCase))
        {
            return open.FirstOrDefault(listed => listed.Active)
                ?? throw new ToolException(ToolErrors.NameOf(ErrorCode.NotReady), "No drawing is open in AutoCAD.");
        }

        var found = open.Where(listed => Names(listed.Name).Contains(wanted, StringComparer.OrdinalIgnoreCase)).ToList();
        return found.Count == 1
            ? found[0]
            : throw new ToolException(
                ToolErrors.ValidationFailed,
                found.Count == 0
                    ? $"No open drawing is named \"{wanted}\". "
                        + (open.Count == 0 ? "No drawing is open in AutoCAD." : $"The open drawings are: {string.Join(", ", open.Select(listed => listed.Name))}.")
                        + " If the drawing the user wants isn't open, ask them to open it."
                    : $"Several open drawings are named \"{wanted}\": {string.Join(", ", found.Select(listed => listed.Name))}. "
                        + "Give the full path of the one the user wants.");
    }

    // The full path, the file name, or the file name without .dwg. Case is ignored, like in Windows.
    private static string[] Names(string name)
    {
        var file = name[(name.LastIndexOfAny(['\\', '/']) + 1)..];
        return [name, file, Path.GetFileNameWithoutExtension(file)];
    }
}

/// <summary>use_drawing's result.</summary>
internal sealed record DrawingChoice
{
    [Description("This conversation's drawing: its full path, or its name if it was never saved. Missing if it has none yet.")]
    public string? Drawing { get; init; }

    [Description("True if that drawing was closed in AutoCAD. Then ask the user which drawing to use.")]
    public bool? Closed { get; init; }

    [Description("The open drawings: full path, or name if never saved. Active is the one selected in AutoCAD.")]
    public required IReadOnlyList<OpenDrawing> OpenDrawings { get; init; }
}
