using System.Reflection;
using AutocadMcp.Protocol;
using AutocadMcp.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace AutocadMcp.Server;

/// <summary>Runs the MCP server until its client leaves.</summary>
internal static class ServerHost
{
    // The process must exit less than 2 s after its client leaves.
    private static readonly TimeSpan StopTimeLimit = TimeSpan.FromSeconds(1);

    /// <param name="log">The server's log file.</param>
    /// <param name="configure">
    /// Adds the transport, and test tools in tests. The real tools are in
    /// <see cref="ToolCatalogue.Tools"/>, so that the catalogue tests check them.
    /// </param>
    /// <param name="findAutocad">
    /// Gives the name of the plugin's pipe. By default, the current user's AutoCAD, chosen with
    /// AUTOCAD_MCP_PID if several are running.
    /// </param>
    /// <param name="settings">From the environment variables (SRV-09). By default, their defaults.</param>
    public static async Task RunAsync(
        LogFile log, Action<IMcpServerBuilder> configure, Func<string>? findAutocad = null, Settings? settings = null)
    {
        var version = typeof(ServerHost).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

        // Without the commit that .NET adds after the "+".
        var shortVersion = version.Split('+')[0];
        log.DeleteOldFiles();
        log.Write($"Server {version}, .NET {Environment.Version}.");
        settings ??= new Settings();
        var audit = new Audit(settings, log, TimeProvider.System, version, Environment.ProcessId);
        if (audit.Start() is { } problem)
        {
            await Console.Error.WriteLineAsync(problem);
        }

        // Only connects for the first call that needs AutoCAD. Closed when the server stops, so
        // that the plugin knows at once.
        await using var autocad = new PipeClient(
            findAutocad ?? FindAutocad,
            new Hello { ProtocolVersion = Handshake.ProtocolVersion, ClientName = "autocad-mcp-server", ClientVersion = shortVersion },
            log.Write);

        // Not CreateApplicationBuilder: it reads appsettings.json in the current folder, which
        // can be the user's project. That file could change the server's settings.
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = StopTimeLimit);
        builder.Services.AddSingleton(autocad);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<Conversations>();

        // Never below Information: at Trace, the SDK logs whole messages, with drawing content.
        // Only MCP messages go to stdout, so the console log goes to stderr. Clients can keep it in
        // their own logs: OpenCode does.
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Services
            .AddSingleton<ILoggerProvider>(_ => new LogProvider(log.Write))
            .AddSingleton<ILoggerProvider>(_ => new LogProvider(Console.Error.WriteLine));

        configure(builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation { Name = "autocad-mcp", Version = shortVersion };
            options.ServerInstructions = ToolCatalogue.Instructions;
        })
        .WithTools(ToolCatalogue.Tools)
        .WithRequestFilters(filters => filters
            // Outside the others, so that it records their results.
            .AddCallToolFilter(next => audit.Filter(autocad, next))
            .AddCallToolFilter(next => ToolErrors.Filter(log, next))

            // Before the arguments are checked: correcting them wouldn't help.
            .AddCallToolFilter(next => settings.ReadOnly ? ToolCatalogue.RefuseWrites(next) : next)

            // Inside ToolErrors.Filter, which makes their exceptions results.
            .AddCallToolFilter(Arguments.Filter)
            .AddCallToolFilter(Results.Filter)
            .AddListToolsFilter(next => ToolCatalogue.List(settings.ReadOnly, next)))
        .WithMessageFilters(filters => filters.AddOutgoingFilter(ToolCatalogue.NeverChanges)));

        // Never disposed: that would wait for a tool that ignores its cancellation, even after
        // the time limit. The process is about to exit anyway.
        var host = builder.Build();
        await host.StartAsync();

        // When its input ends, the SDK lets the running tools finish, however long they take.
        // Stopping the host cancels them. Not before StartAsync, which fails on a stopped host.
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        _ = host.Services.GetRequiredService<ITransport>().MessageReader.Completion.ContinueWith(
            _ => lifetime.StopApplication(), TaskScheduler.Default);

        await host.WaitForShutdownAsync();

        // Before "Stopped.", which must be the last line: closing the connection is logged too.
        await autocad.DisposeAsync();
        log.Write("Stopped.");
    }

    // AutoCAD 2026 only runs on Windows. Elsewhere, the server still runs, for its tests.
    private static string FindAutocad() => OperatingSystem.IsWindows()
        ? PipeNames.Find()
        : throw new ProtocolException(ErrorCode.NotReady, "AutoCAD 2026 only runs on Windows.");
}
