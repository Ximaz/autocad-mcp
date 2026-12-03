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

// Without this, AutoCAD would look for commands in every class. There are none yet.
[assembly: CommandClass(typeof(EntryPoint))]

namespace AutocadMcp.Plugin;

/// <summary>
/// AutoCAD creates it when it loads the plugin, and calls both methods on its main thread.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "AutoCAD calls Terminate, never Dispose.")]
public sealed class EntryPoint : IExtensionApplication
{
    private static readonly TimeSpan StopTimeLimit = TimeSpan.FromSeconds(2);

    private readonly LogFile log = new("plugin", LogFile.DefaultFolder, Environment.ProcessId, TimeProvider.System);

    private RequestQueue? queue;
    private Dispatcher<Document>? dispatcher;
    private PipeHost? host;

    [SuppressMessage("Design", "CA1031", Justification = "Nothing may escape into AutoCAD.")]
    public void Initialize()
    {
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
        var handlers = new Dispatcher<Document>(
            requests,
            () => Application.DocumentManager.MdiActiveDocument,
            static document => document.LockDocument(),
            log.Write);
        var pluginVersion = typeof(EntryPoint).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        var autocadVersion = (string)Application.GetSystemVariable("ACADVER");
        var locale = (string)Application.GetSystemVariable("LOCALE");
        handlers.Add(
            DrawingInfo.Method,
            changesDrawing: false,
            ProtocolJsonContext.Default.NoParams,
            GetDrawingInfo.Create(autocadVersion, locale, pluginVersion));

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

        var pipeName = PipeNames.ForProcess(Environment.ProcessId);
        host = new PipeHost(
            pipeName, ack, (request, cancel, progress) => handlers.RunAsync(request, progress, cancel), log.Write);
        host.Start();
        log.Write($"Listening on {pipeName}.");
    }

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
