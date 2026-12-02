using System.Reflection;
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
    /// Adds the transport, and test tools in tests. Add the real tools in this method instead, so
    /// that the catalogue tests check them.
    /// </param>
    public static async Task RunAsync(LogFile log, Action<IMcpServerBuilder> configure)
    {
        var version = typeof(ServerHost).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        log.DeleteOldFiles();
        log.Write($"Server {version}, .NET {Environment.Version}.");

        // Not CreateApplicationBuilder: it reads appsettings.json in the current folder, which
        // can be the user's project. That file could change the server's settings.
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = StopTimeLimit);

        // Never below Information: at Trace, the SDK logs whole messages, with drawing content.
        // Only MCP messages go to stdout, so the console log goes to stderr.
        builder.Logging
            .SetMinimumLevel(LogLevel.Information)
            .AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace)
            .Services.AddSingleton<ILoggerProvider>(_ => new LogFileProvider(log));

        configure(builder.Services.AddMcpServer(options =>
        {
            // Without the commit that .NET adds after the "+".
            options.ServerInfo = new Implementation { Name = "autocad-mcp", Version = version.Split('+')[0] };
            options.ServerInstructions = ToolCatalogue.Instructions;

            // Otherwise, tools/list is an error until there is a tool (TOOL-01).
            options.Capabilities = new ServerCapabilities { Tools = new ToolsCapability() };
        })
        .WithRequestFilters(filters => filters
            .AddCallToolFilter(next => ToolErrors.Filter(log, next))

            // Inside ToolErrors.Filter, which makes its exception a result.
            .AddCallToolFilter(Arguments.Filter)
            .AddListToolsFilter(ToolCatalogue.List))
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
        log.Write("Stopped.");
    }
}
