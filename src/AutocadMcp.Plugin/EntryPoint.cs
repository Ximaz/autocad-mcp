using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Runtime;
using AutocadMcp.Plugin;
using AutocadMcp.Plugin.Handlers;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;
using AutocadMcp.Shared;
using Application = Autodesk.AutoCAD.ApplicationServices.Core.Application;

[assembly: ExtensionApplication(typeof(EntryPoint))]

// Without this, AutoCAD would look for commands in every class.
[assembly: CommandClass(typeof(EntryPoint))]

namespace AutocadMcp.Plugin;

/// <summary>
/// AutoCAD creates it when it loads the plugin, and calls both methods on its main thread.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "AutoCAD calls Terminate, never Dispose.")]
public sealed class EntryPoint : IExtensionApplication
{
    private static readonly TimeSpan StopTimeLimit = TimeSpan.FromSeconds(2);

    // For MCPSTATUS, whose method is static.
    private static EntryPoint? loaded;

    private readonly LogFile log = new(
        "plugin", LogFile.DefaultFolder, Environment.ProcessId, TimeProvider.System, UserParts.Current);

    private RequestQueue? queue;
    private Dispatcher<Document>? dispatcher;
    private PipeHost? host;
    private StatusReport? status;
    private string pluginVersion = "";
    private string pipeName = "";

    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD.")]
    public void Initialize()
    {
        loaded = this;
        var start = Stopwatch.GetTimestamp();
        try
        {
            Start();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            log.Write(string.Create(CultureInfo.InvariantCulture, $"Started in {elapsed:F0} ms."));
        }
        catch (System.Exception e)
        {
            // With the message: it doesn't come from a request, and it names a missing file.
            log.Write($"Could not start: {e}");
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD.")]
    public void Terminate()
    {
        try
        {
            Stop();
        }
        catch (System.Exception e)
        {
            // With the message, like in Initialize.
            log.Write($"Could not stop: {e}");
        }
    }

    // Start and Stop are separate methods, so that Initialize and Terminate can catch the error
    // if AutocadMcp.Protocol.dll is missing. .NET loads it just before the method that uses it runs.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Start()
    {
        log.DeleteOldFiles();

        // The requests run in AutoCAD's Idle event. Measured in AutoCAD 2026 (see PLG-02, #24):
        // - With a dialog open, posted work still ran, but Idle didn't come. So only Idle is safe.
        // - On its own, Idle took up to 463 ms to come. After posting an empty message, up to 3.1 ms.
        var mainThread = System.Threading.SynchronizationContext.Current
            ?? throw new InvalidOperationException("AutoCAD's main thread has no SynchronizationContext.");
        var requests = new RequestQueue(
            () => Application.IsQuiescent, () => mainThread.Post(static _ => { }, null));
        pluginVersion = Version;
        var autocadVersion = (string)Application.GetSystemVariable("ACADVER");
        var locale = (string)Application.GetSystemVariable("LOCALE");
        var handlers = NewDispatcher(requests, autocadVersion, locale, log.Write);

        queue = requests;
        dispatcher = handlers;
        Application.Idle += OnIdle;
        Application.DocumentManager.DocumentToBeDestroyed += OnDrawingClosing;

        var ack = new HelloAck
        {
            ProtocolVersion = Handshake.ProtocolVersion,
            PluginVersion = pluginVersion,
            AutocadVersion = autocadVersion,
            Locale = locale,
            Methods = handlers.Methods,
        };
        log.Write(
            $"Plugin {ack.PluginVersion}, AutoCAD {ack.AutocadVersion}, language {ack.Locale}, .NET {Environment.Version}.");

        pipeName = PipeNames.ForProcess(Environment.ProcessId);
        var report = new StatusReport(TimeProvider.System, UserParts.Current);
        status = report;
        host = new PipeHost(
            pipeName,
            ack,
            (request, cancel, progress) => report.WatchAsync(request, handlers.RunAsync(request, progress, cancel)),
            log.Write);
        host.Start();
        log.Write($"Listening on {pipeName}.");
    }

    /// <summary>This plugin's version.</summary>
    internal static string Version => typeof(EntryPoint).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    /// <summary>A dispatcher with every method. The headless tests (TST-07) use it too.</summary>
    /// <param name="requests">Runs the requests.</param>
    /// <param name="autocadVersion">ACADVER.</param>
    /// <param name="locale">LOCALE.</param>
    /// <param name="log">The plugin's log.</param>
    internal static Dispatcher<Document> NewDispatcher(
        RequestQueue requests, string autocadVersion, string locale, Action<string> log)
    {
        var handlers = new Dispatcher<Document>(
            requests,
            () => Application.DocumentManager.MdiActiveDocument,
            () => Application.DocumentManager.Cast<Document>(),
            // Each lock is one undo step. Named, so that AutoCAD's undo list shows the assistant's
            // steps (TOOL-12). A request that takes several steps (PLG-04) is several undo steps:
            // one lock for the whole request also took in what the user did meanwhile (seen on the VM).
            static document => document.LockDocument(DocumentLockMode.Write, "AUTOCADMCP", "AutoCAD MCP", true),
            static document => document.Name,
            log);
        handlers.Add(
            DrawingInfo.Method,
            changesDrawing: false,
            ProtocolJsonContext.Default.NoParams,
            GetDrawingInfo.Create(autocadVersion, locale, Version));
        handlers.AddWithoutDrawing(DrawingOpening.Method, ProtocolJsonContext.Default.DrawingOpening, DrawingFiles.Open(handlers.IdOf));
        handlers.AddWithoutDrawing(DrawingCreation.Method, ProtocolJsonContext.Default.DrawingCreation, DrawingFiles.New(handlers.IdOf));
        handlers.Add(DrawingCopy.Method, changesDrawing: true, ProtocolJsonContext.Default.DrawingCopy, DrawingFiles.Copy());
        handlers.Add(LayerList.Method, changesDrawing: false, ProtocolJsonContext.Default.LayerListParams, ListLayers.Create());
        handlers.Add(BlockListParams.Method, changesDrawing: false, ProtocolJsonContext.Default.BlockListParams, ListBlocks.Create());
        handlers.Add(BlockImport.Method, changesDrawing: true, ProtocolJsonContext.Default.BlockImport, ImportBlocks.Create());
        handlers.Add(EntityDetailsQuery.Method, changesDrawing: false, ProtocolJsonContext.Default.EntityDetailsQuery, GetEntities.Create());
        handlers.Add(EntityQuery.Method, changesDrawing: false, ProtocolJsonContext.Default.EntityQuery, QueryEntities.Create());
        handlers.Add(LayerChanges.Method, changesDrawing: true, ProtocolJsonContext.Default.LayerChanges, ManageLayers.Create(log));
        handlers.Add(EntityCreation.Method, changesDrawing: true, ProtocolJsonContext.Default.EntityCreation, CreateEntities.Create(log));
        handlers.Add(EntityChanges.Method, changesDrawing: true, ProtocolJsonContext.Default.EntityChanges, ModifyEntities.Create(log));
        handlers.Add(EntityMatch.Method, changesDrawing: false, ProtocolJsonContext.Default.EntityMatch, MatchEntities.Create());
        handlers.Add(EntityDeletion.Method, changesDrawing: true, ProtocolJsonContext.Default.EntityDeletion, DeleteEntities.Create(log));
        return handlers;
    }

    /// <summary>What MCPSTATUS writes. The headless tests (TST-07) check it.</summary>
    internal static string Status() => loaded?.StatusText() ?? "The autocad-mcp plugin isn't loaded.";

    /// <summary>
    /// MCPSTATUS (PLG-06): the plugin's state, for support and smoke tests. It changes nothing.
    /// With only a global name, MCPSTATUS and _MCPSTATUS work in every language of AutoCAD.
    /// Static, so that AutoCAD doesn't create an EntryPoint for each drawing.
    /// </summary>
    [CommandMethod("MCPSTATUS")]
    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD.")]
    public static void ShowStatus()
    {
        var editor = Application.DocumentManager.MdiActiveDocument?.Editor;
        try
        {
            // WriteMessage formats its text like string.Format: an error message can contain braces.
            editor?.WriteMessage("\n{0}\n", Status());
        }
        catch (System.Exception e)
        {
            // With the message, like in Initialize: it doesn't come from a request.
            loaded?.log.Write($"MCPSTATUS failed: {e}");
            editor?.WriteMessage("\nMCPSTATUS failed. Log file: {0}\n", loaded?.log.CurrentPath);
        }
    }

    // Separate, like Start: it uses AutocadMcp.Protocol.dll, which can be missing.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string StatusText() =>
        host is null || queue is null || status is null
            ? $"The autocad-mcp plugin didn't start. Log file: {log.CurrentPath}"
            : status.Text(pluginVersion, pipeName, host.Clients, queue.Count, log.CurrentPath);

    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD.")]
    private void OnIdle(object? sender, EventArgs e)
    {
        try
        {
            queue?.RunNext();
        }
        catch (System.Exception error)
        {
            log.Write($"Could not run the next request: {ExceptionText.ForLog(error)}");
        }
    }

    // Stop doesn't remove it: once no request runs, it does nothing.
    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD.")]
    private void OnDrawingClosing(object? sender, DocumentCollectionEventArgs e)
    {
        try
        {
            dispatcher?.DrawingClosing(e.Document);
        }
        catch (System.Exception error)
        {
            log.Write($"Could not check which drawing is closing: {ExceptionText.ForLog(error)}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Stop()
    {
        Application.Idle -= OnIdle;
        if (host is null)
        {
            return;
        }

        // The host never needs the main thread, so it can stop while this waits.
        log.Write(host.DisposeAsync().AsTask().Wait(StopTimeLimit)
            ? "Stopped."
            : "The pipe host didn't stop in time.");
    }
}
