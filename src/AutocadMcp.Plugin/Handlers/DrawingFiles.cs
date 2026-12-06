using System.Globalization;
using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.ApplicationServices.Core;
using Autodesk.AutoCAD.DatabaseServices;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The open_drawing, new_drawing and save_copy methods (TOOL-11). The first two run in AutoCAD's
/// application context, where requests run (see the Idle event in EntryPoint), and AutoCAD selects
/// the drawing they open. Closing a drawing needs AcMgd, so there is no close_drawing.
/// </summary>
internal static class DrawingFiles
{
    /// <param name="idOf">The dispatcher's: the ID that list_drawings gives a drawing (SRV-12).</param>
    public static Func<DrawingOpening, long, Response> Open(Func<Document, string> idOf) =>
        (parameters, requestId) =>
        {
            var documents = Application.DocumentManager;
            if (documents.Cast<Document>().FirstOrDefault(document => OwnPath(document) is { } own
                && own.Equals(parameters.Path, StringComparison.OrdinalIgnoreCase)) is { } open)
            {
                documents.MdiActiveDocument = open;
                return Opened(requestId, open, idOf, alreadyOpen: true);
            }

            return File.Exists(parameters.Path)
                ? Added(requestId, idOf, () => documents.AppContextOpenDocument(parameters.Path), $"AutoCAD didn't open {parameters.Path}.")
                : Response.Failure(requestId, ErrorCode.InvalidArguments, $"No file is at {parameters.Path}. Ask the user for the drawing's full path.");
        };

    /// <param name="idOf">Like in Open.</param>
    public static Func<DrawingCreation, long, Response> New(Func<Document, string> idOf) =>
        (parameters, requestId) =>
        {
            if (parameters.Template is { } template && !File.Exists(template))
            {
                return Response.Failure(
                    requestId,
                    ErrorCode.InvalidArguments,
                    $"No template is at {template}. Leave template out for the user's default one, or ask the user for its full path.");
            }

            var chosen = parameters.Template ?? DefaultTemplate();
            return Added(requestId, idOf, () => Application.DocumentManager.AppContextNewDocument(chosen), "AutoCAD didn't create a drawing.");
        };

    // In the current DWG format. Locked: AutoCAD needs it to save.
    // ponytail: Database.SaveAs, not AutoCAD's SAVEAS, so the drawing stays unsaved in AutoCAD. Seen
    // on the VM: a drawing never saved then takes the copy's name. SAVEAS would need the command
    // context, and selects the drawing.
    public static Handler<DrawingCopy, Document> Copy() =>
        (parameters, context) =>
        {
            if (parameters.Problem(OwnPath(context.Drawing), File.Exists) is { } problem)
            {
                return Response.Failure(context.RequestId, ErrorCode.InvalidArguments, problem);
            }

            context.Drawing.Database.SaveAs(parameters.Path, DwgVersion.Current);
            return new Response
            {
                Id = context.RequestId,
                Result = JsonSerializer.SerializeToElement(new SavedCopy { Path = parameters.Path }, ProtocolJsonContext.Default.SavedCopy),
            };
        };

    // A saved drawing's name is its full path. One never saved only has a name, like Drawing1.dwg.
    private static string? OwnPath(Document document) =>
        FilePaths.TryNormalize(document.Name, [FilePaths.Drawing], out var path, out _) ? path : null;

    // The drawing that AutoCAD adds: one it has after, and not before.
    private static Response Added(long requestId, Func<Document, string> idOf, Action add, string failed)
    {
        var before = Application.DocumentManager.Cast<Document>().ToList();
        add();
        return Application.DocumentManager.Cast<Document>().FirstOrDefault(document => !before.Contains(document)) is { } added
            ? Opened(requestId, added, idOf, alreadyOpen: false)
            : Response.Failure(requestId, ErrorCode.HandlerFailed, failed);
    }

    private static Response Opened(long requestId, Document document, Func<Document, string> idOf, bool alreadyOpen) => new()
    {
        Id = requestId,
        Drawing = document.Name,
        Result = JsonSerializer.SerializeToElement(
            new OpenedDrawing { Id = idOf(document), Name = document.Name, AlreadyOpen = alreadyOpen ? true : null },
            ProtocolJsonContext.Default.OpenedDrawing),
    };

    // The user's template for QNEW, or else AutoCAD's own for the units that new drawings start with.
    private static string DefaultTemplate() =>
        HostApplicationServices.Current.GetEnvironmentVariable("QnewTemplate") is { Length: > 0 } qnew && File.Exists(qnew)
            ? qnew
            : Convert.ToInt32(Application.GetSystemVariable("MEASUREINIT"), CultureInfo.InvariantCulture) == 1 ? "acadiso.dwt" : "acad.dwt";
}
